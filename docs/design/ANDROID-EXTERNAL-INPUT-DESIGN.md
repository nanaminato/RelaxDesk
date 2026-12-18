# Android external input design

## Scope and baseline
Improve Android Viewer for USB OTG, Bluetooth HID, wireless receivers, external touchpads and desktop environments such as Samsung DeX. Android owns standard HID drivers; no USB permission, custom driver or new dependency is required for normal system input. This is a design proposal, not an implementation.

Existing `src/RelaxDesk.Android/RemoteSessionActivity.Input.cs` handles OnStageTouch, OnStageGenericMotion, OnKeyDown/Up, AndroidKeyMapper and CoreRemoteInput. Generic motion already handles hover, vertical/horizontal wheel and secondary/middle/navigation buttons; primary clicks travel through touch. Touchpad mode can therefore incorrectly affect physical mouse clicks and drags. Keyboard mapping coverage and physical hardware behavior remain to be verified.

## Goals
- Automatically distinguish physical mouse, keyboard, touch and stylus; allow simultaneous use without manual device-mode selection.
- Preserve existing direct touch and virtual touchpad gestures.
- Reuse CoreRemoteInput move/button/wheel/key and existing session transport; avoid protocol changes unless a demonstrated requirement warrants one.
- Keep APK footprint and dependencies essentially unchanged.

## Architecture
Introduce a small AndroidInputRouter (or equivalent existing abstractions), with TouchInputHandler, MouseInputHandler and KeyboardInputHandler. Keep platform event adaptation separate from testable state and coordinate mapping. Do not introduce a general plugin framework. Reuse viewport transforms and existing session input gating. Gamepad handling is a future optional extension.

### P0: physical mouse
Classify using InputDevice sources and MotionEvent tool type, including mouse, touchpad and touchscreen; account for mixed source flags and OEM differences. Route mouse events before touch gesture handling. Physical mouse uses absolute viewport mapping independent of touchpadMode. Handle hover, move while pressed, primary/secondary/middle/back/forward buttons, double clicks, drag and release. Preserve ordering (position before button) and avoid duplicate primary transitions when Android emits both touch and generic motion events. Track button state per device and reconcile button-state changes. Do not turn a held primary mouse button into a touch long-press right click. Define behavior outside video bounds: no new remote press outside content, but release existing remote presses even outside content.

### P0: keyboard
Evaluate DispatchKeyEvent as a session-focused interception point; avoid duplicate dispatch with OnKeyDown/Up and RemoteImeEditText. Forward mapped physical key down/up and repeat, preserving left/right modifiers, extended keys, navigation, function keys, numpad and layout behavior. Audit AndroidKeyMapper and use explicit mappings rather than treating Android scan codes as Windows scan codes. Preserve IME text composition and local editing of settings/overlays; avoid duplicate committed text and raw key events. Document OS-reserved shortcuts (Home, app switching, OEM shortcuts) that cannot be intercepted; provide existing or explicit remote shortcut controls where appropriate. Do not promise universal Alt+Tab or Meta capture.

### P0: lifecycle and safety
Respect CanSendInput and InputSuspended for all paths, including keyboard. Track pressed keys/buttons by device, with aggregate ownership where devices share a key. Register InputManager device listener during active lifecycle; release affected inputs on removal, cancellation, focus loss, pause, session suspension/disconnect and capture loss. Reuse ReleaseAllInputs for session-wide reset, clear local state even if transport is unavailable, and ensure host-side disconnect cleanup. Prevent stuck modifiers and mouse buttons, and avoid forwarding local UI interactions.

### P1: optional pointer capture
On API 26+ offer a session-only optional captured mouse mode using RequestPointerCapture and captured pointer events. Use relative deltas mapped through existing viewport logic; maintain cursor state and avoid duplicate hover events. Release capture on focus loss, leaving session, disconnect or explicit escape/control. Provide visible state and a reliable touch-accessible exit. Fall back to absolute mouse mode on unsupported devices or capture denial. Avoid double cursor where platform behavior allows; never force capture by default.

### P1: wheel and desktop mode
Accumulate fractional horizontal/vertical scroll units per device instead of rounding away small events; preserve sign and remainder, reset on removal. Verify high-resolution wheel and external touchpad scrolling. Test DeX/windowed mode, focus transitions, resizing, DPI and coordinate mapping, and keyboard shortcuts. Keep local system navigation available.

### P2: future scope
External display routing and multi-display UX; optional gamepad mapping and stylus pressure/tilt. These are not prerequisites for standard keyboard/mouse support and may require separate protocol decisions.

## Verification and acceptance
Add deterministic tests for source classification, duplicate button suppression, touchpad-mode independence, absolute/relative mapping, fractional scroll, modifier ownership, repeat, cancellation and device removal. Extend Android emulator tests for keyboard and mouse where feasible; emulator tests do not substitute for physical HID testing.

Manual matrix: USB OTG keyboard/mouse, Bluetooth keyboard/mouse, 2.4 GHz receiver, external touchpad, DeX where available. Test both touch modes, simultaneous touch/mouse, all five buttons, hover, drag, double click, horizontal/vertical wheel, Ctrl/Shift/Alt combinations, function/numpad keys, IME composition, local overlay focus, unplug while held, background/resume, reconnect and optional capture exit. Verify remote Windows receives correct down/up ordering and no stuck inputs. Confirm existing touch gestures and text entry regressions are absent. Record Android version, device and limitations.

## Delivery order
1. P0 source routing and physical mouse separation.
2. P0 keyboard focus/mapping and lifecycle cleanup.
3. P1 pointer capture, precision scrolling and desktop-mode verification.
4. P2 only after separate prioritization.

No runtime changes are included in this design PR. Hardware validation and mapper audit are implementation tasks.
