# MX-Ergo-Remap
Vibecoded Alternative to Logi Options for the MX Ergo, adds new functionality like HyperShift layers

The Buttons diagram keeps button dots visible and highlights click and tilt regions when hovered. Select a button and use the Single press / Double-tap tabs in its action sheet to assign actions to either gesture. A mapped left click sends a complete click when tapped; holding the source for 150 ms keeps the mouse button down for dragging. When a double-tap action is assigned, ordinary single actions wait up to 300 ms for a second press; hold actions remain immediate.

Point and scroll settings include device-side pointer speed, standard or inverted wheel direction, and smooth scrolling. Pointer speed uses the MX Ergo's HID++ pointer-motion scaling feature (50% is the 1× default) and does not change Windows pointer settings. Scroll direction and smooth scrolling require the receiver's wheel-interception feature. The sidebar also shows the mouse's reported battery level and charging state.

Use Settings to reset button bindings.

If the receiver stops reporting while the mouse is asleep, ErgoControl periodically reconnects so its button settings are reapplied when the mouse wakes.

The Actions library groups built-in actions into recommended, media, mouse, keyboard, and Windows shortcuts. Media actions control system volume and the active media session; Windows shortcuts include desktop, task view, clipboard history, screenshots, and common system locations. Create reusable PowerShell actions with a one-line command; they run non-interactively in a hidden Windows PowerShell process when triggered. Only use commands you trust.
