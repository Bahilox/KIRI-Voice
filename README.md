# KIRI Voice

**Current development version: 5.0**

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
Pushes to `main` build a Windows x64 self-contained ZIP and publish a GitHub Release. The app must have an update-check/install feature implemented before updates can be installed automatically from inside the client. Until then, download the latest ZIP from Releases and replace the old application folder after closing KIRI Voice.

## Current client features
- WebRTC peer-to-peer voice with WebSocket signaling.
- Participant profiles and avatars; avatars are synchronized to users joining an active room.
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
