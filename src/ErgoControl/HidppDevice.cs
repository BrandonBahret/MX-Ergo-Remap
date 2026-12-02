using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ErgoControl;

/// <summary>
/// MX Ergo HID++ transport. It opens only the Logitech receiver's short and long
/// vendor HID collections (usage page FF00, usages 0001 and 0002), never a system-wide mouse hook.
///
/// Threading model: after initialization, the long-report stream has one event reader
/// and a separate short-report stream has one receiver-notification reader. Runtime
/// commands write under ioGate; long-report acknowledgements are completed by its reader.
/// </summary>
public sealed class HidppDevice : IDisposable
{
    const ushort VendorId = 0x046D, ProductId = 0xC52B;
    const ushort VendorUsagePage = 0xFF00, ShortReportUsage = 0x0001, LongReportUsage = 0x0002;
    const ushort ReprogrammableControlsV4 = 0x1B04, ChangeHostFeature = 0x1814;
    const byte SetCidReportingFunction = 0x31; // function 0x30, software ID 1
    const ushort WheelFeature = 0x2130;        // low-res wheel; this is what the MX Ergo exposes (0x2120/0x2121 are absent)
    const byte SetWheelModeFunction = 0x11;    // function 1 (set mode: 1 = HID++ events, 0 = native), software ID 1
    const ushort PointerSpeedFeature = 0x2205; // device-side pointer-motion scaling
    const byte SetPointerSpeedFunction = 0x11;  // function 1, software ID 1
    const ushort BatteryStatusFeature = 0x1000;
    const byte ReceiverDeviceIndex = 0xFF, ReceiverWirelessStatusNotification = 0x41;
    const byte ReceiverNotificationsRegister = 0x00, ReceiverConnectionRegister = 0x02;
    const int ReceiverWirelessNotificationFlags = 0x000900; // wireless status + software present
    const int ConnectionProbeIntervalMs = 10 * 1000;
    const int ConnectionProbeFailureLimit = 2;
    // The event carries one signed byte per notch (+1 / -1). HID convention says positive = scroll up, but that has
    // NOT been verified on this unit. If scroll up/down feel swapped, change this to -1.
    const int WheelUpSign = 1;
    const int AckTimeoutMs = 1200;
    const uint DigcfPresent = 0x02, DigcfDeviceInterface = 0x10;
    const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    const uint FileShareRead = 0x01, FileShareWrite = 0x02, OpenExisting = 3, FileFlagOverlapped = 0x40000000;

    // Intercepted controls. Left click (0x0050), right click (0x0051) and the virtual control (0x00D7)
    // are deliberately absent and are never diverted.
    static readonly (ushort Cid, string Name)[] Controls =
    {
        (0x0052, "Middle button"),
        (0x0053, "Back"),
        (0x0056, "Forward"),
        (0x00ED, "Precision Mode"),
        (0x005B, "Wheel tilt left"),
        (0x005D, "Wheel tilt right"),
    };

    static string? NameOf(ushort cid)
    {
        foreach (var c in Controls) if (c.Cid == cid) return c.Name;
        return null;
    }

    CancellationTokenSource? cancellation;
    Task? worker;
    FileStream? stream;
    // Pointer-speed requests use the short-report collection; replies arrive on the long-report stream.
    FileStream? pointerSpeedStream;
    FileStream? receiverStatusStream;
    byte controlsIndex, hostIndex;
    byte pointerSpeedIndex;
    byte batteryIndex;
    int? batteryPercentage;
    bool batteryCharging;
    volatile int pointerSpeedRaw = 0x0100;
    volatile bool connected;
    volatile bool receiverNotificationsEnabled;
    volatile bool disposed;
    volatile bool interceptDesired = true;

    readonly SemaphoreSlim ioGate = new(1, 1);   // serializes every HID write / command
    readonly object pressedLock = new();
    HashSet<ushort> pressed = new();

    readonly object ackLock = new();
    TaskCompletionSource<byte[]?>? pendingAck;   // completed by the reader loop
    byte pendingFeature, pendingFunction;        // which response completes pendingAck

    // Wheel (feature 0x2130). Optional: wheelIndex stays 0 if the device doesn't expose it.
    byte wheelIndex;
    byte wheelOriginalMode;                      // resolution / invert bits as found; target bit always cleared
    volatile int wheelMultiplier = 1;            // always 1: this feature reports whole notches
    volatile bool wheelWanted;                   // app wants the wheel diverted (applied on every (re)connect)
    volatile bool wheelDiverted;                 // what the device is actually set to

    /// <summary>(source name, pressed). Raised once per hardware transition.</summary>
    public event Action<string, bool>? ButtonChanged;
    public event Action<bool>? ConnectionChanged;
    public event Action<int, int>? HostChanged;
    public event Action<int>? PointerSpeedChanged;
    public event Action<int?, bool>? BatteryStatusChanged;
    /// <summary>Signed wheel movement in notches; positive = scroll up. Only raised while diverted.</summary>
    public event Action<int>? WheelMoved;
    public event Action<string>? DiagnosticChanged;
    string stage = "Starting";

    /// <summary>Whether the six controls should currently be diverted (applied on every (re)connect).</summary>
    public bool InterceptionEnabled => interceptDesired;

    /// <summary>True when connected and the device exposes the wheel feature, so the wheel can be diverted.</summary>
    public bool WheelSupported => connected && wheelIndex != 0;   // feature 0x2130 present

    /// <summary>Wheel units per notch. Always 1 for this device (no hi-res reporting).</summary>
    public int WheelMultiplier => wheelMultiplier;

    public bool Connected => connected;

    /// <summary>True when connected and the device exposes pointer-motion scaling.</summary>
    public bool PointerSpeedSupported => connected && pointerSpeedIndex != 0;

    /// <summary>Device-side pointer scale in 8.8 fixed point; 256 is 1x.</summary>
    public int PointerSpeedRaw => pointerSpeedRaw;

    public bool BatterySupported => connected && batteryIndex != 0;

    public int? BatteryPercentage => batteryPercentage;

    public bool IsCharging => batteryCharging;

    void SetStage(string message)
    {
        stage = message;
        DiagnosticChanged?.Invoke(message);
    }

    public void Start()
    {
        if (worker != null) return;
        cancellation = new CancellationTokenSource();
        worker = Task.Run(() => RunAsync(cancellation.Token));
    }

    public bool SwitchHost(int host)
    {
        var current = stream;
        if (!connected || current == null || (host < 0 || host > 1)) return false;
        bool got = false;
        try
        {
            got = ioGate.Wait(250);
            if (!got) return false;
            byte[] report = NewReport();
            report[2] = hostIndex;
            report[3] = 0x11; // Change Host function 1, software ID 1
            report[4] = (byte)host;
            current.Write(report, 0, report.Length);
            current.Flush();
            return true; // The device disconnects from this receiver after switching.
        }
        catch { return false; }
        finally { if (got) ioGate.Release(); }
    }

    /// <summary>
    /// Turns diversion of all six controls on or off at runtime. Returns true only if every write was
    /// acknowledged (or if the device is not connected, in which case the state is applied on connect).
    /// The acknowledgement is read by the event-reader loop, never by the caller.
    /// </summary>
    public async Task<bool> SetInterceptionAsync(bool enable)
    {
        var io = stream;
        if (!connected || io == null)
        {
            interceptDesired = enable; // applied by InitializeAsync on the next connect
            return true;
        }

        if (!await ioGate.WaitAsync(3000)) return false;
        try
        {
            if (!connected || stream != io) { interceptDesired = enable; return true; }
            foreach (var c in Controls)
            {
                if (!await SendAndAwaitAckAsync(io, BuildDivertReport(c.Cid, enable)))
                {
                    // Roll back to the previous state (best effort, writes only).
                    RestoreState(io, !enable);
                    SetStage($"Could not {(enable ? "enable" : "disable")} interception for {c.Name}; previous state restored.");
                    return false;
                }
            }
            interceptDesired = enable;
            if (!enable) ClearPressed();
            return true;
        }
        catch
        {
            try { RestoreState(io, !enable); } catch { }
            return false;
        }
        finally { ioGate.Release(); }
    }

    // Sends one HID++ request and waits for the reader loop to see its response (same feature index and
    // function byte) or a HID++ 2.0 error for that feature.
    async Task<bool> SendAndAwaitAckAsync(FileStream io, byte[] report)
        => await SendAndAwaitResponseAsync(io, report) != null;

    async Task<byte[]?> SendAndAwaitResponseAsync(FileStream io, byte[] report, CancellationToken token = default)
    {
        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (ackLock) { pendingAck = tcs; pendingFeature = report[2]; pendingFunction = report[3]; }
        try
        {
            await io.WriteAsync(report.AsMemory(0, report.Length));
            await io.FlushAsync();
            var done = await Task.WhenAny(tcs.Task, Task.Delay(AckTimeoutMs, token));
            return done == tcs.Task ? tcs.Task.Result : null;
        }
        finally { lock (ackLock) { if (ReferenceEquals(pendingAck, tcs)) pendingAck = null; } }
    }

    // Called only from the reader loop. Returns true if the report was consumed as a command response.
    bool TryCompleteAck(byte[] r, int read)
    {
        lock (ackLock)
        {
            var tcs = pendingAck;
            if (tcs == null) return false;
            if (read >= 6 && r[2] == pendingFeature && r[3] == pendingFunction)
            {
                var response = new byte[read];
                Array.Copy(r, response, read);
                pendingAck = null; tcs.TrySetResult(response); return true;
            }
            if (read >= 6 && r[2] == 0xFF && r[3] == pendingFeature) // HID++ 2.0 error response
            {
                pendingAck = null; tcs.TrySetResult(null); return true;
            }
            return false;
        }
    }

    void FailPendingAck()
    {
        lock (ackLock) { var t = pendingAck; pendingAck = null; t?.TrySetResult(null); }
    }

    byte[] BuildDivertReport(ushort cid, bool enable)
    {
        var r = NewReport();
        r[2] = controlsIndex; r[3] = SetCidReportingFunction;
        r[4] = (byte)(cid >> 8); r[5] = (byte)(cid & 0xFF);
        r[6] = enable ? (byte)0x03 : (byte)0x02;   // 0x03 divert + valid, 0x02 no divert + valid
        r[7] = (byte)(cid >> 8); r[8] = (byte)(cid & 0xFF); // target CID == original CID
        return r;
    }

    byte[] BuildWheelModeReport(byte flags)
    {
        var r = NewReport();
        r[2] = wheelIndex; r[3] = SetWheelModeFunction;
        r[4] = flags;   // 1 = deliver wheel movement as HID++ events instead of native scrolling, 0 = native
        return r;
    }

    /// <summary>
    /// Diverts the scroll wheel to HID++ notifications (true) or gives it back to Windows (false). While diverted the
    /// mouse sends no native scroll at all, so the caller must re-inject whatever scrolling it still wants.
    /// Returns true if the state was applied, or will be applied on the next connect.
    /// </summary>
    public async Task<bool> SetWheelDiversionAsync(bool enable)
    {
        wheelWanted = enable;
        var io = stream;
        if (!connected || io == null) return true;      // applied by InitializeWheelAsync on the next connect
        if (wheelIndex == 0) return !enable;            // nothing to divert; turning it off is trivially fine

        if (!await ioGate.WaitAsync(3000)) return false;
        try
        {
            if (!connected || stream != io) return true;
            if (wheelDiverted == enable) return true;
            byte flags = enable ? (byte)0x01 : wheelOriginalMode;
            if (!await SendAndAwaitAckAsync(io, BuildWheelModeReport(flags)))
            {
                SetStage($"Could not {(enable ? "divert" : "release")} the scroll wheel.");
                return false;
            }
            wheelDiverted = enable;
            return true;
        }
        catch { return false; }
        finally { ioGate.Release(); }
    }

    public async Task<bool> SetPointerSpeedAsync(int raw)
    {
        if (raw < 32 || raw > 768) return false;
        var responseIo = stream;
        var requestIo = pointerSpeedStream ?? responseIo;
        if (!connected || responseIo == null || requestIo == null || pointerSpeedIndex == 0) return false;
        bool useShortReport = pointerSpeedStream != null;
        if (!await ioGate.WaitAsync(3000)) return false;
        try
        {
            if (!connected || stream != responseIo) return false;
            var report = useShortReport ? NewShortReport() : NewReport();
            report[2] = pointerSpeedIndex; report[3] = SetPointerSpeedFunction;
            report[4] = (byte)(raw >> 8); report[5] = (byte)raw;
            bool acknowledged = await SendAndAwaitAckAsync(requestIo, report);
            int? applied = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                applied = await ReadPointerSpeedRawAsync(requestIo, useShortReport);
                if (applied == raw) break;
                if (attempt < 2) await Task.Delay(120);
            }

            if (!acknowledged && applied != raw)
            {
                SetStage("The MX Ergo did not acknowledge the pointer-speed change.");
                return false;
            }

            pointerSpeedRaw = applied ?? raw;
            PointerSpeedChanged?.Invoke(pointerSpeedRaw);
            return true;
        }
        finally { ioGate.Release(); }
    }

    async Task<int?> ReadPointerSpeedRawAsync(FileStream io, bool useShortReport)
    {
        var query = useShortReport ? NewShortReport() : NewReport();
        query[2] = pointerSpeedIndex; query[3] = 0x01;
        var response = await SendAndAwaitResponseAsync(io, query);
        if (response == null || response.Length < 6) return null;
        int raw = (response[4] << 8) | response[5];
        return raw == 0 ? null : raw;
    }

    // Best-effort, write-only. Used on shutdown and when initialization fails.
    void RestoreWheel(FileStream io)
    {
        if (wheelIndex == 0 || !wheelDiverted) return;
        try
        {
            var r = BuildWheelModeReport(wheelOriginalMode);
            io.Write(r, 0, r.Length); io.Flush();
            wheelDiverted = false;
        }
        catch { }
    }

    // Best-effort, write-only: attempts every control even if one write throws.
    void RestoreState(FileStream io, bool enable)
    {
        foreach (var c in Controls)
        {
            try
            {
                var r = BuildDivertReport(c.Cid, enable);
                io.Write(r, 0, r.Length); io.Flush();
            }
            catch { }
        }
    }

    async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                SetStage("Searching for Logitech receiver HID++ collection...");
                var candidate = TryOpenReceiverCollection(LongReportUsage);
                if (candidate == null)
                {
                    SetStage("Receiver HID++ collection not found or could not be opened (046D:C52B, usage FF00/0002).");
                    await Task.Delay(1800, token);
                    continue;
                }
                stream = candidate;
                pointerSpeedStream = TryOpenReceiverCollection(ShortReportUsage);
                receiverStatusStream = TryOpenReceiverCollection(ShortReportUsage);
                SetStage("Receiver collection opened. Querying MX Ergo features...");
                if (!await InitializeAsync(candidate, token))
                {
                    candidate.Dispose(); stream = null;
                    pointerSpeedStream?.Dispose(); pointerSpeedStream = null;
                    receiverStatusStream?.Dispose(); receiverStatusStream = null;
                    await Task.Delay(1800, token);
                    continue;
                }
                connected = true;
                ConnectionChanged?.Invoke(true);
                SetStage(interceptDesired
                    ? "Connected. MX Ergo button interception is active; waiting for button events."
                    : "Connected. Button interception is off; buttons behave natively.");
                await ReadEventsAsync(candidate, token);
                if (!token.IsCancellationRequested) SetStage("HID++ input stream ended; reconnecting...");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                SetStage($"HID++ error during {stage}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                connected = false;
                wheelDiverted = false;   // the device forgets its mode when it drops off
                FailPendingAck();
                ClearPressed(); // raises release events so held synthetic inputs are freed
                // On shutdown Dispose() owns the stream so it can restore native behavior first.
                if (!token.IsCancellationRequested)
                {
                    try { stream?.Dispose(); } catch { }
                    stream = null;
                    try { pointerSpeedStream?.Dispose(); } catch { }
                    pointerSpeedStream = null;
                    try { receiverStatusStream?.Dispose(); } catch { }
                    receiverStatusStream = null;
                }
                ConnectionChanged?.Invoke(false);
            }
            if (!token.IsCancellationRequested) await Task.Delay(1800, token);
        }
    }

    async Task<bool> InitializeAsync(FileStream io, CancellationToken token)
    {
        // Resolve feature indexes at runtime; indexes are device/session specific.
        SetStage("Querying Reprogrammable Controls V4 feature (0x1B04)...");
        var root = NewReport(); root[2] = 0x00; root[3] = 0x01;
        root[4] = (byte)(ReprogrammableControlsV4 >> 8); root[5] = (byte)(ReprogrammableControlsV4 & 0xFF);
        await WriteReportAsync(io, root, token);
        var controls = await ReadReportAsync(io, token, 1800);
        if (controls == null || controls[0] != 0x11 || controls[2] != 0x00 || controls[4] == 0x00)
        {
            SetStage("No valid response to Reprogrammable Controls V4 query. Response: " + Hex(controls));
            return false;
        }
        controlsIndex = controls[4];

        SetStage($"Controls feature found at index 0x{controlsIndex:X2}. Querying Change Host (0x1814)...");
        var hostQuery = NewReport(); hostQuery[2] = 0x00; hostQuery[3] = 0x01;
        hostQuery[4] = (byte)(ChangeHostFeature >> 8); hostQuery[5] = (byte)(ChangeHostFeature & 0xFF);
        await WriteReportAsync(io, hostQuery, token);
        var hostFeature = await ReadReportAsync(io, token, 1800);
        if (hostFeature == null || hostFeature[0] != 0x11 || hostFeature[2] != 0x00 || hostFeature[4] == 0x00)
        {
            SetStage("No valid response to Change Host feature query. Response: " + Hex(hostFeature));
            return false;
        }
        hostIndex = hostFeature[4];

        SetStage($"Change Host feature found at index 0x{hostIndex:X2}. Reading active host...");
        var hostState = NewReport(); hostState[2] = hostIndex; hostState[3] = 0x01;
        await WriteReportAsync(io, hostState, token);
        var hostReply = await ReadReportAsync(io, token, 1200);
        if (hostReply != null && hostReply[0] == 0x11 && hostReply[2] == hostIndex)
            HostChanged?.Invoke(hostReply[4], hostReply[5]);

        await InitializePointerSpeedAsync(io, pointerSpeedStream, token);
        await InitializeBatteryAsync(io, token);
        await InitializeWheelAsync(io, token);

        // Configure all six controls. Acknowledgements are read here because the event reader
        // has not started yet, so this is the only reader.
        bool enable = interceptDesired;
        foreach (var c in Controls)
        {
            SetStage($"{(enable ? "Enabling" : "Clearing")} diversion for {c.Name} (CID 0x{c.Cid:X4})...");
            var report = BuildDivertReport(c.Cid, enable);
            await WriteReportAsync(io, report, token);
            byte[]? skipped = null;
            var ack = await ReadMatchingAsync(io, token, AckTimeoutMs, r => IsAckFor(r) || IsError(r), r => skipped = r);
            if (ack == null || IsError(ack))
            {
                SetStage($"{c.Name} diversion was not acknowledged. Response: " + Hex(ack) + (skipped != null ? " Last unrelated report: " + Hex(skipped) : "") + " Restoring native behavior.");
                // The device may have accepted writes whose acks were lost, so restore all six.
                RestoreState(io, false);
                RestoreWheel(io);
                return false;
            }
        }
        await EnableReceiverConnectionNotificationsAsync(token);
        if (receiverNotificationsEnabled && receiverStatusStream is FileStream statusIo)
            await RequestReceiverConnectionScanAsync(statusIo, token);
        return true;
    }

    async Task EnableReceiverConnectionNotificationsAsync(CancellationToken token)
    {
        receiverNotificationsEnabled = false;
        var io = receiverStatusStream;
        if (io == null) return;

        var flagsReply = await SendReceiverRegisterAsync(io, 0x81, ReceiverNotificationsRegister, 0, 0, 0, token);
        if (!IsReceiverRegisterReply(flagsReply, 0x81, ReceiverNotificationsRegister))
        {
            SetStage("Could not read Logitech receiver connection-notification flags.");
            return;
        }

        int flags = (flagsReply![4] << 16) | (flagsReply[5] << 8) | flagsReply[6];
        flags |= ReceiverWirelessNotificationFlags;
        var setReply = await SendReceiverRegisterAsync(
            io,
            0x80,
            ReceiverNotificationsRegister,
            (byte)(flags >> 16),
            (byte)(flags >> 8),
            (byte)flags,
            token);
        if (!IsReceiverRegisterReply(setReply, 0x80, ReceiverNotificationsRegister))
        {
            SetStage("Could not enable Logitech receiver connection notifications.");
            return;
        }

        receiverNotificationsEnabled = true;
    }

    static bool IsReceiverRegisterReply(byte[]? report, byte subId, byte register) =>
        report is { Length: >= 7 } &&
        report[0] == 0x10 &&
        report[1] == ReceiverDeviceIndex &&
        report[2] == subId &&
        report[3] == register;

    static async Task<byte[]?> SendReceiverRegisterAsync(
        FileStream io,
        byte subId,
        byte register,
        byte value0,
        byte value1,
        byte value2,
        CancellationToken token)
    {
        var request = NewShortReport();
        request[1] = ReceiverDeviceIndex;
        request[2] = subId;
        request[3] = register;
        request[4] = value0;
        request[5] = value1;
        request[6] = value2;
        await WriteReportAsync(io, request, token);
        return await ReadShortReportAsync(io, token, AckTimeoutMs);
    }

    // Optional: pointer speed is a device-side 8.8 fixed-point multiplier (0x0100 = 1x).
    // A missing feature must not prevent button remapping or wheel controls from connecting.
    async Task InitializePointerSpeedAsync(FileStream io, FileStream? pointerIo, CancellationToken token)
    {
        pointerSpeedIndex = 0;
        var requestIo = pointerIo ?? io;
        bool useShortReport = pointerIo != null;
        var find = useShortReport ? NewShortReport() : NewReport();
        find[2] = 0x00; find[3] = 0x01;
        find[4] = (byte)(PointerSpeedFeature >> 8); find[5] = (byte)(PointerSpeedFeature & 0xFF);
        await WriteReportAsync(requestIo, find, token);
        var found = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && ((r[2] == 0x00 && r[3] == 0x01) || (r[2] == 0xFF && r[3] == 0x00)));
        if (found == null || found[2] == 0xFF || found[4] == 0) return;

        byte index = found[4];
        var query = useShortReport ? NewShortReport() : NewReport();
        query[2] = index; query[3] = 0x01;
        await WriteReportAsync(requestIo, query, token);
        var reply = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && ((r[2] == index && r[3] == 0x01) || (r[2] == 0xFF && r[3] == index)));
        if (reply == null || reply[2] == 0xFF) return;

        int raw = (reply[4] << 8) | reply[5];
        if (raw == 0) return;
        pointerSpeedIndex = index;
        pointerSpeedRaw = raw;
        PointerSpeedChanged?.Invoke(raw);
    }

    async Task InitializeBatteryAsync(FileStream io, CancellationToken token)
    {
        batteryIndex = 0;
        batteryPercentage = null;
        batteryCharging = false;

        var find = NewReport(); find[2] = 0x00; find[3] = 0x01;
        find[4] = (byte)(BatteryStatusFeature >> 8); find[5] = (byte)(BatteryStatusFeature & 0xFF);
        await WriteReportAsync(io, find, token);
        var found = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && r[1] == 0x01 && ((r[2] == 0x00 && r[3] == 0x01) || (r[2] == 0xFF && r[3] == 0x00)));
        if (found == null || found[2] == 0xFF || found[4] == 0) return;

        byte index = found[4];
        batteryIndex = index;
        var query = NewReport(); query[2] = index; query[3] = 0x01;
        await WriteReportAsync(io, query, token);
        var reply = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && r[1] == 0x01 &&
                 ((r[2] == index && r[3] == 0x01) || (r[2] == 0xFF && r[3] == index)),
            r =>
            {
                if (r[0] == 0x11 && r[1] == 0x01 && r[2] == index && r[3] == 0x00)
                    ProcessBatteryStatus(r, r.Length);
            });
        if (reply == null || reply[2] == 0xFF) return;
        ProcessBatteryStatus(reply, reply.Length);
    }

    // Optional step: a device without feature 0x2130 simply can't have its wheel rebound.
    // Nothing here may fail the connection. Like the rest of initialization it is the only reader.
    async Task InitializeWheelAsync(FileStream io, CancellationToken token)
    {
        wheelIndex = 0; wheelDiverted = false; wheelMultiplier = 1; wheelOriginalMode = 0;

        SetStage("Querying wheel feature (0x2130)...");
        var find = NewReport(); find[2] = 0x00; find[3] = 0x01;
        find[4] = (byte)(WheelFeature >> 8); find[5] = (byte)(WheelFeature & 0xFF);
        await WriteReportAsync(io, find, token);
        var found = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && ((r[2] == 0x00 && r[3] == 0x01) || (r[2] == 0xFF && r[3] == 0x00)));
        if (found == null || found[2] == 0xFF || found[4] == 0x00)
        {
            SetStage("This device doesn't expose the wheel feature (0x2130); scroll rebinding is unavailable.");
            return;
        }
        byte index = found[4];

        // function 0: get mode -> byte 4 = 1 while the wheel is diverted to HID++ events
        var modeQuery = NewReport(); modeQuery[2] = index; modeQuery[3] = 0x01;
        await WriteReportAsync(io, modeQuery, token);
        var modeReply = await ReadMatchingAsync(io, token, 1200,
            r => r[0] == 0x11 && ((r[2] == index && r[3] == 0x01) || (r[2] == 0xFF && r[3] == index)));
        if (modeReply == null || modeReply[2] == 0xFF)
        {
            SetStage("Wheel mode query failed; scroll rebinding is unavailable. Response: " + Hex(modeReply));
            return;
        }

        byte mode = modeReply[4];
        wheelIndex = index;
        wheelOriginalMode = (byte)(mode & 0xFE);   // what "native" means for this unit; bit 0 is ours

        bool want = wheelWanted;
        if (!want && (mode & 0x01) == 0) return;   // already native and we don't want it: leave the device alone

        // Either divert it, or undo a diversion left behind by an earlier crashed session.
        SetStage(want ? "Diverting the scroll wheel..." : "Clearing a leftover wheel diversion...");
        await WriteReportAsync(io, BuildWheelModeReport(want ? (byte)0x01 : wheelOriginalMode), token);
        var ack = await ReadMatchingAsync(io, token, AckTimeoutMs,
            r => r[0] == 0x11 && ((r[2] == index && r[3] == SetWheelModeFunction) || (r[2] == 0xFF && r[3] == index)));
        wheelDiverted = want && ack != null && ack[2] != 0xFF;
        if (want && !wheelDiverted) SetStage("The scroll wheel could not be diverted. It keeps scrolling normally. Response: " + Hex(ack));
    }

    // Matches on feature index + function only, as the original working code did. Writes are strictly
    // one-at-a-time, so the next 0x31 response belongs to the write just sent.
    bool IsAckFor(byte[] r) =>
        r[0] == 0x11 && r[2] == controlsIndex && r[3] == SetCidReportingFunction;

    bool IsError(byte[] r) => r[0] == 0x11 && r[2] == 0xFF && r[3] == controlsIndex;

    async Task ReadEventsAsync(FileStream io, CancellationToken token)
    {
        byte[] buffer = new byte[20];
        using var disconnected = new CancellationTokenSource();
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, disconnected.Token);
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var shortIo = receiverStatusStream;
        var wirelessReader = receiverNotificationsEnabled && shortIo != null
            ? ReadWirelessStatusAsync(shortIo, io, disconnected, readCancellation.Token)
            : Task.CompletedTask;
        var monitor = MonitorConnectionAsync(io, monitorCancellation.Token, disconnected);
        try
        {
            while (!token.IsCancellationRequested && !disconnected.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await io.ReadAsync(buffer.AsMemory(0, buffer.Length), readCancellation.Token);
                }
                catch (OperationCanceledException) when (disconnected.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException) when (disconnected.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException) when (disconnected.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return;
                }
                if (read <= 0) break;
                if (read < 4 || buffer[0] != 0x11 || buffer[1] != 0x01) continue;
                if (TryCompleteAck(buffer, read)) continue;
                if (batteryIndex != 0 && buffer[2] == batteryIndex && buffer[3] == 0x00)
                {
                    ProcessBatteryStatus(buffer, read);
                    continue;
                }
                if (wheelIndex != 0 && buffer[2] == wheelIndex && buffer[3] == 0x00) { ProcessWheel(buffer, read); continue; }
                if (buffer[2] != controlsIndex || buffer[3] != 0x00) continue;
                ProcessSnapshot(buffer, read);
            }
        }

        finally
        {
            readCancellation.Cancel();
            monitorCancellation.Cancel();
            await Task.WhenAll(monitor, wirelessReader);
        }
    }

    async Task RequestReceiverConnectionScanAsync(FileStream io, CancellationToken token)
    {
        await ioGate.WaitAsync(token);
        try
        {
            var request = NewShortReport();
            request[1] = ReceiverDeviceIndex;
            request[2] = 0x80 | ReceiverConnectionRegister;
            request[3] = 0x00;
            request[4] = 0x02;
            await WriteReportAsync(io, request, token);
        }
        finally { ioGate.Release(); }
    }

    async Task ReadWirelessStatusAsync(
        FileStream shortIo,
        FileStream longIo,
        CancellationTokenSource disconnected,
        CancellationToken token)
    {
        byte[] report = new byte[7];
        try
        {
            while (!token.IsCancellationRequested)
            {
                int offset = 0;
                while (offset < report.Length)
                {
                    int read = await shortIo.ReadAsync(report.AsMemory(offset, report.Length - offset), token);
                    if (read <= 0) return;
                    offset += read;
                }

                if (report[0] != 0x10 ||
                    report[1] != 0x01 ||
                    report[2] != ReceiverWirelessStatusNotification ||
                    report[3] == 0x00 ||
                    (report[4] & 0x40) == 0)
                    continue;

                SetStage("MX Ergo disconnected from the Logitech receiver.");
                disconnected.Cancel();
                connected = false;
                ConnectionChanged?.Invoke(false);
                longIo.Dispose();
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (disconnected.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (disconnected.IsCancellationRequested) { }
    }

    async Task MonitorConnectionAsync(FileStream io, CancellationToken token, CancellationTokenSource disconnected)
    {
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(ConnectionProbeIntervalMs, token);
                if (await ProbeConnectionAsync(io, token))
                {
                    failures = 0;
                    continue;
                }

                if (++failures < ConnectionProbeFailureLimit) continue;
                SetStage("MX Ergo stopped responding; reconnecting to the receiver...");
                disconnected.Cancel();
                connected = false;
                ConnectionChanged?.Invoke(false);
                io.Dispose();
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    async Task<bool> ProbeConnectionAsync(FileStream io, CancellationToken token)
    {
        await ioGate.WaitAsync(token);
        try
        {
            if (!connected || stream != io) return false;
            var request = NewReport();
            request[2] = controlsIndex;
            request[3] = 0x01; // Read the control count from the paired mouse, not receiver host state.
            var response = await SendAndAwaitResponseAsync(io, request, token);
            return response is { Length: >= 6 } && response[4] != 0;
        }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
        finally { ioGate.Release(); }
    }

    // Wheel-movement event (feature 0x2130, event 0): byte 4 = signed delta in notches, one report per notch.
    void ProcessWheel(byte[] b, int read)
    {
        if (read < 5) return;
        int delta = (sbyte)b[4];
        if (delta == 0) return;
        WheelMoved?.Invoke(delta * WheelUpSign);
    }

    void ProcessBatteryStatus(byte[] report, int read)
    {
        if (read < 7 || report[6] > 1) return;
        bool charging = report[6] == 0x01;
        byte level = report[4];
        if (level <= 100 && !(charging && level == 0))
            batteryPercentage = level;
        batteryCharging = charging;
        BatteryStatusChanged?.Invoke(batteryPercentage, batteryCharging);
    }

    // Diverted-buttons event: bytes 4..11 hold up to four big-endian CIDs = everything currently held.
    void ProcessSnapshot(byte[] buffer, int read)
    {
        var now = new HashSet<ushort>();
        for (int i = 4; i + 1 < read && i <= 10; i += 2)
        {
            ushort cid = (ushort)((buffer[i] << 8) | buffer[i + 1]);
            if (cid != 0 && NameOf(cid) != null) now.Add(cid);
        }

        var changes = new List<(string, bool)>();
        lock (pressedLock)
        {
            foreach (var c in pressed) if (!now.Contains(c)) changes.Add((NameOf(c)!, false));
            foreach (var c in now) if (!pressed.Contains(c)) changes.Add((NameOf(c)!, true));
            pressed = now;
        }
        foreach (var (name, down) in changes) ButtonChanged?.Invoke(name, down);
    }

    // Emits a release for everything still marked held and clears the state.
    void ClearPressed()
    {
        List<ushort> held;
        lock (pressedLock) { held = new List<ushort>(pressed); pressed = new HashSet<ushort>(); }
        foreach (var c in held) ButtonChanged?.Invoke(NameOf(c)!, false);
    }

    static async Task WriteReportAsync(FileStream io, byte[] report, CancellationToken token)
    {
        await io.WriteAsync(report.AsMemory(0, report.Length), token);
        await io.FlushAsync(token);
    }

    static async Task<byte[]?> ReadReportAsync(FileStream io, CancellationToken token, int timeoutMs)
    {
        byte[] report = new byte[20];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);
        int offset = 0;
        try
        {
            while (offset < report.Length)
            {
                int n = await io.ReadAsync(report.AsMemory(offset, report.Length - offset), timeout.Token);
                if (n <= 0) return null;
                offset += n;
            }
            return report;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    static async Task<byte[]?> ReadShortReportAsync(FileStream io, CancellationToken token, int timeoutMs)
    {
        byte[] report = new byte[7];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);
        int offset = 0;
        try
        {
            while (offset < report.Length)
            {
                int read = await io.ReadAsync(report.AsMemory(offset, report.Length - offset), timeout.Token);
                if (read <= 0) return null;
                offset += read;
            }
            return report;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    // Initialization only: skips unrelated reports until one satisfies match or the deadline passes.
    static async Task<byte[]?> ReadMatchingAsync(FileStream io, CancellationToken token, int timeoutMs, Func<byte[], bool> match, Action<byte[]>? onSkipped = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0) return null;
            var r = await ReadReportAsync(io, token, (int)left);
            if (r == null) return null;
            if (match(r)) return r;
            onSkipped?.Invoke(r);
        }
    }

    static string Hex(byte[]? data) => data == null ? "<timeout/no report>" : Convert.ToHexString(data);

    static byte[] NewShortReport() => new byte[7] { 0x10, 0x01, 0, 0, 0, 0, 0 };
    static byte[] NewReport() => new byte[20] { 0x11, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    static FileStream? TryOpenReceiverCollection(ushort usage)
    {
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr set = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) return null;
        try
        {
            for (uint i = 0; ; i++)
            {
                var iface = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref iface)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref iface, IntPtr.Zero, 0, out int needed, IntPtr.Zero);
                if (needed <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref iface, detail, needed, out _, IntPtr.Zero)) continue;
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W has DevicePath at byte offset 4 on both architectures.
                    // cbSize is 8 on x64, but that does not change the DevicePath field offset.
                    IntPtr pathPtr = IntPtr.Add(detail, 4);
                    string path = Marshal.PtrToStringUni(pathPtr) ?? "";
                    if (!path.Contains($"VID_{VendorId:X4}&PID_{ProductId:X4}", StringComparison.OrdinalIgnoreCase)) continue;
                    using var probe = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
                    if (probe.IsInvalid) continue;
                    var attrs = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
                    if (!HidD_GetAttributes(probe, ref attrs) || attrs.VendorId != VendorId || attrs.ProductId != ProductId) continue;
                    if (!HidD_GetPreparsedData(probe, out IntPtr preparsed)) continue;
                    bool correctUsage;
                    try
                    {
                        var caps = new HidpCaps { Reserved = new ushort[17] };
                        correctUsage = HidP_GetCaps(preparsed, ref caps) == 0x00110000 && caps.UsagePage == VendorUsagePage && caps.Usage == usage;
                    }
                    finally { HidD_FreePreparsedData(preparsed); }
                    if (!correctUsage) continue;
                    var handle = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
                    if (!handle.IsInvalid) return new FileStream(handle, FileAccess.ReadWrite, 64, true);
                    handle.Dispose();
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var io = stream;
        var pointerIo = pointerSpeedStream;
        var statusIo = receiverStatusStream;
        try { cancellation?.Cancel(); } catch { }          // 1. stop the reader
        try { ClearPressed(); } catch { }                   // 2. release pressed-button state
        if (io != null && controlsIndex != 0)               // 3. restore all six, best effort
        {
            bool got = false;
            try { got = ioGate.Wait(500); } catch { }
            try { RestoreState(io, false); RestoreWheel(io); }
            finally { if (got) { try { ioGate.Release(); } catch { } } }
        }
        try { io?.Dispose(); } catch { }                    // 4. only now close the stream
        try { pointerIo?.Dispose(); } catch { }
        try { statusIo?.Dispose(); } catch { }
        pointerSpeedStream = null;
        receiverStatusStream = null;
        try { worker?.Wait(700); } catch { }
        try { cancellation?.Dispose(); } catch { }          // 5. sync resources
        try { ioGate.Dispose(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)] struct SpDeviceInterfaceData { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct HidAttributes { public int Size; public ushort VendorId; public ushort ProductId; public ushort VersionNumber; }
    [StructLayout(LayoutKind.Sequential)] struct HidpCaps
    {
        public ushort Usage, UsagePage;
        public byte InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
        public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HidAttributes attributes);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsedData);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps capabilities);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize, out int requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}


