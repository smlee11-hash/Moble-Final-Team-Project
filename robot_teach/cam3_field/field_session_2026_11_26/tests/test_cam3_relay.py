"""Exercise the actual relay with local TCP peers, without camera/robot IO."""
import asyncio
import socket
import unittest

from robot_teach.tools.cam3_stream_relay.cam3_stream_relay import Relay


class RelayTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.servers = []

    async def asyncTearDown(self):
        for server in self.servers:
            server.close()
            await server.wait_closed()

    async def server(self, handler, port=0):
        server = await asyncio.start_server(handler,'127.0.0.1',port)
        self.servers.append(server)
        return server.sockets[0].getsockname()[1]

    async def request(self, port):
        reader, writer = await asyncio.open_connection('127.0.0.1',port)
        writer.write(b'GET /stream HTTP/1.0\r\n\r\n')
        await writer.drain()
        try:
            return await asyncio.wait_for(reader.read(),6)
        finally:
            writer.close()
            await writer.wait_closed()

    async def test_mjpeg_request_and_frame_are_passed_without_modification(self):
        requests=[]
        response=b'HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n\r\n--frame\r\n\xff\xd8image\xff\xd9'
        async def upstream(reader,writer):
            requests.append(await reader.readuntil(b'\r\n\r\n'))
            writer.write(response);await writer.drain();writer.close()
            await writer.wait_closed()
        source=await self.server(upstream)
        relay=Relay('127.0.0.1',source)
        target=await self.server(relay.handle)
        self.assertEqual(await self.request(target),response)
        self.assertEqual(requests,[b'GET /stream HTTP/1.0\r\n\r\n'])

    async def test_upstream_restart_allows_next_client_without_service_restart(self):
        reserve=socket.socket();reserve.bind(('127.0.0.1',0))
        source=reserve.getsockname()[1];reserve.close()
        relay=Relay('127.0.0.1',source);target=await self.server(relay.handle)
        self.assertEqual(await self.request(target),b'')
        async def upstream(reader,writer):
            await reader.readuntil(b'\r\n\r\n')
            writer.write(b'new frame');await writer.drain();writer.close()
            await writer.wait_closed()
        await self.server(upstream,source)
        self.assertEqual(await self.request(target),b'new frame')

    async def test_client_limit_does_not_cancel_existing_viewer(self):
        release=asyncio.Event()
        async def upstream(reader,writer):
            writer.write(b'frame');await writer.drain()
            await release.wait();writer.close();await writer.wait_closed()
        source=await self.server(upstream)
        relay=Relay('127.0.0.1',source,max_clients=1);target=await self.server(relay.handle)
        reader,writer=await asyncio.open_connection('127.0.0.1',target)
        try:
            self.assertEqual(await asyncio.wait_for(reader.readexactly(5),2),b'frame')
            extra,extra_writer=await asyncio.open_connection('127.0.0.1',target)
            self.assertEqual(await asyncio.wait_for(extra.read(),2),b'')
            extra_writer.close();await extra_writer.wait_closed()
            self.assertFalse(reader.at_eof())
        finally:
            release.set();writer.close();await writer.wait_closed()
