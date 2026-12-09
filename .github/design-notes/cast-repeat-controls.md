# Cast playback repeat controls

## Why

Watermelon can control playback and shuffle on another Melon device, but Loop (repeat) is disabled while casting. Repeat belongs to the receiving player; it isn't a property of the server queue. The cast connection doesn't currently send repeat commands or report the receiver's repeat mode. The Galia seek build adds seek only. Listening Party repeat is a separate feature and should stay separate.

## Proposed behavior

- A receiver that supports cast repeat advertises that capability and reports its current mode: Off, All, or One. Older receivers continue to work unchanged; the controller leaves Loop disabled until it knows repeat is supported and has a mode to display.
- Add a cast command that sets an explicit mode rather than cycling on the receiver. Reuse the existing cast authorization, target lookup, and private-device rules. Validate the mode at the server and return a clear unsupported response for older receivers.
- Watermelon and Galia apply incoming commands to their own local player, not to a party or another cast target. A receiver sends fresh state after applying a command or when its user changes Loop locally. The controller displays the receiver's latest confirmed mode and falls back to its own unchanged mode when casting ends.
- Start with updating Melon's shared protocol contract, then ship receiver and controller support. Keep repeat out of the persistent server queue and leave the Listening Party API alone.

## Watermelon readiness contract

Watermelon is prepared to opt in only after the existing state-external feature lookup returns the repeat capability and a watched DEVICE STATE frame contains verified repeat state. For the implementing server and receivers:

- Feature name: repeat.
- Optional watched state fields: Device (the exact registered receiver name, stamped by the server for the watched target) and Repeat (off, all, or one). Omit these on older peers. The controller ignores repeat state for other devices.
- Planned command: POST /api/stream/repeat-external with deviceName and mode query values. The server must not enable this capability until the target supports the command and can broadcast effective state.
- The response accepts or rejects the request; only a state broadcast changes the displayed mode. Older servers and receivers remain usable with Loop disabled while casting.

## Acceptance checks

- Cast from Watermelon to Galia; set Off, All, and One while playing or paused. The receiver loops as selected and its reported mode matches the UI.
- Change Loop on the receiving device while being watched. The controller updates without reopening the queue. Retries don't cycle twice; stale replies from a previous target don't change the newly selected target's state.
- Test old server and older receivers, reconnect, target switches, private devices, and active Listening Parties. Unsupported modes or targets never fall back to changing the controller's own Loop setting.

Docs only. No API, playback, or deployment changes in this PR.

