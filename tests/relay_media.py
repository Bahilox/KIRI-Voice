"""Two-client binary relay test for voice and screen-share fallback.

Run against a locally started KIRI Voice relay:
    py -3 tests/relay_media.py
"""
import asyncio
import os
import websockets

ROOM = "b" * 64
BASE = "ws://127.0.0.1:5187/ws/" + ROOM

async def main():
    async with websockets.connect(BASE + "/alice") as sender:
        async with websockets.connect(BASE + "/bob") as receiver:
            # Join/host notifications are text messages; skip them.
            for _ in range(4):
                try:
                    await asyncio.wait_for(receiver.recv(), 0.1)
                except asyncio.TimeoutError:
                    break

            for media_type, size in ((1, 640), (2, 60 * 1024)):
                media = os.urandom(size)
                await sender.send(b"KIR1" + bytes([media_type]) + media)
                packet = await asyncio.wait_for(receiver.recv(), 5)
                assert isinstance(packet, bytes), "media relay must remain binary"
                assert packet[:4] == b"KIR1", "relay magic mismatch"
                sender_length = packet[4]
                sender_id = packet[5:5 + sender_length].decode("ascii")
                assert sender_id == "alice", "relay must stamp authenticated sender"
                assert packet[5 + sender_length] == media_type, "media type mismatch"
                assert packet[6 + sender_length:] == media, "media payload changed"
            print("PASS: voice and 60 KB screen frames relayed intact with authenticated sender ID")

asyncio.run(main())