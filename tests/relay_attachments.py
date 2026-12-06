"""Run against a locally started relay: python tests/relay_attachments.py (pip install websockets)."""
import asyncio, base64, hashlib, json, os, uuid
import websockets

async def main():
    url = 'ws://127.0.0.1:5187/ws/' + 'a' * 64
    async with websockets.connect(url + '/alice') as sender:
        async with websockets.connect(url + '/bob') as receiver:
            data = os.urandom(100_000)
            transfer = uuid.uuid4().hex
            packets = [{'Kind': 'begin', 'Id': transfer, 'Name': 'photo.bin', 'Size': len(data)}]
            packets += [{'Kind': 'chunk', 'Id': transfer, 'Data': base64.b64encode(data[i:i+24576]).decode()} for i in range(0, len(data), 24576)]
            packets += [{'Kind': 'end', 'Id': transfer, 'Data': hashlib.sha256(data).hexdigest()}]
            for packet in packets:
                await sender.send('FILE|' + json.dumps(packet))
            received = []
            while len(received) < len(packets):
                message = await asyncio.wait_for(receiver.recv(), 5)
                if message.startswith('FILE|'):
                    prefix, user, payload = message.split('|', 2)
                    assert user == 'alice', 'relay must stamp actual sender'
                    received.append(json.loads(payload))
            assert received == packets, 'relay preserves order and payload'
            rebuilt = b''.join(base64.b64decode(p['Data']) for p in received if p['Kind'] == 'chunk')
            assert rebuilt == data
            await sender.send('CHAT|still responsive')
            assert await asyncio.wait_for(receiver.recv(), 5) == 'CHAT|alice|still responsive'
            print('PASS: two-client relay, chunk ordering, sender stamping, bytes, chat after transfer')

asyncio.run(main())
