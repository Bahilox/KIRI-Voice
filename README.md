# KIRI Voice

**Current development version: 5.9.14**

KIRI Voice is a Windows voice-chat client and a relay server, developed in one repository.

## Components
- `src/`: Windows WPF client.
- `Server/`: ASP.NET Core WebSocket relay.
- `render.yaml`: Render Blueprint for a free public relay deployment.
- `.github/workflows/release.yml`: Windows build and GitHub Release automation.

## Public relay deployment
1. Sign in to Render and connect the GitHub account.
2. Create a new Blueprint from this repository.
3. Render reads `render.yaml`, builds `Server/Dockerfile`, and deploys the relay.
4. Copy the service HTTPS URL and use `wss://<service-host>/ws/<room>/<user>` in the KIRI Voice client.

The free Render service may sleep after 15 minutes without inbound traffic. It wakes when a new HTTP request or WebSocket connection arrives. It is suitable for testing, not guaranteed 24/7 production use.

## Releases and updates
Pushes to main build a Windows x64 self-contained ZIP and publish a GitHub Release. KIRI Voice checks for a newer GitHub release on startup, shows an update offer, verifies the ZIP with SHA-256, and installs only after the user accepts. Local Downloads, including Downloads/Chats, are preserved during updates.

## Current client features
- WebRTC peer-to-peer voice with WebSocket signaling.
- Persistent one-to-one and group text chats work independently of voice calls; histories are stored locally on each computer.
- Participant profiles and avatars; avatars are synchronized to users joining an active room.
- Friend names always come from each person's own profile; local renaming of another person is not available. Profile-name changes update saved friend cards and chat labels.
- Automatically disconnect a voice room after 15 minutes when only one participant remains; the countdown resets when another participant joins.
- The microphone starts enabled automatically when joining a voice room.
- Screen sharing includes the mouse cursor and can be expanded into a borderless full-screen viewer (Esc or double-click to close).
- Green avatar outlines indicate detected speech, including when audio uses the room relay.
- Per-participant playback gain from 0% to 300%.
- Screen/window sharing through WebRTC DataChannels, with local preview cards.
- Optional system-audio loopback sharing through a WebRTC DataChannel.
- The voice-call panel and call-only controls are hidden outside an active call.
- The headset button deafen-mutes incoming audio and the microphone; un-deafening restores playback but leaves the microphone muted.
- Audio-device dropdowns use a high-contrast dark theme and rounded controls.

## Current limitations
- Sharing an individual Chrome tab is not available in the native WPF client yet; select the Chrome window instead.
- The screen picker previews windows and displays, but capture quality and frame rate depend on the host PC and network.
- Do not use for sensitive/private conversations until authentication, room access control, and abuse protection are added.

## Text chats and files (5.9.14)
- Open the Чат button beside any friend to start or continue a direct conversation without joining a voice call.
- Group conversations are available for groups of three or more participants from a voice room and remain in the group-chat list after the call ends.
- Each computer saves its own chat history as JSONL files in Downloads/Chats. Direct and group chat histories remain available after restarting KIRI Voice.
- Text messages are relayed through the Render presence connection while recipients are online. Render does not store chat history. Messages sent while a recipient is offline remain only on the sender's computer and are not queued for later delivery.
- Use the paperclip inside the message field during an active voice room, review the selected file, then press Send. Enter sends; Shift+Enter adds a line.
- File cards and metadata appear in chat, but file contents transfer directly over WebRTC P2P in 24 KB chunks only after the recipient clicks Download. Render does not relay file bytes. If a direct P2P path cannot be established, the file is not sent.
- PNG, JPEG/JFIF, GIF (first frame) and BMP have inline previews. Other formats appear as file cards.
- Received files are stored in Downloads beside KiriVoice.exe; chat history is stored separately in Downloads/Chats. Run the app from a writable folder.
- Downloads have unique sanitized filenames and are checked with SHA-256 before becoming available. Partial files are removed on disconnect; interrupted transfers must be resent. Incoming downloads are refused when free disk space is insufficient.
- Files are never executed automatically; a file card opens Explorer with the downloaded file selected. A file is considered received only after its size and SHA-256 checksum are verified.
