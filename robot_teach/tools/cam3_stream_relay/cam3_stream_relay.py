"""Fixed upstream TCP relay for CAM3 MJPEG; no robot or camera SDK access."""
import argparse
import asyncio
import logging
import signal


class Relay:
    def __init__(self, host, port, max_clients=2):
        self.host, self.port = host, port
        self.max_clients = max_clients
        self.clients = 0

    async def handle(self, reader, writer):
        if self.clients >= self.max_clients:
            writer.close()
            await writer.wait_closed()
            return
        self.clients += 1
        upstream = None
        tasks = []
        try:
            remote, upstream = await asyncio.wait_for(
                asyncio.open_connection(self.host, self.port), timeout=4)

            async def pipe(source, target):
                while True:
                    data = await source.read(32768)
                    if not data:
                        return
                    target.write(data)
                    await target.drain()

            tasks = [asyncio.create_task(pipe(reader, upstream)),
                     asyncio.create_task(pipe(remote, writer))]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        except (OSError, asyncio.TimeoutError) as exc:
            logging.warning('CAM3 upstream unavailable: %s', exc)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            for connection in (writer, upstream):
                if connection is not None:
                    connection.close()
                    try:
                        await connection.wait_closed()
                    except (OSError, asyncio.CancelledError):
                        pass
            self.clients -= 1


async def main(args):
    relay = Relay(args.upstream_host, args.upstream_port)
    server = await asyncio.start_server(relay.handle, args.bind, args.port)
    logging.info('CAM3_RELAY: %s:%d -> %s:%d', args.bind, args.port,
                 args.upstream_host, args.upstream_port)
    stopped = asyncio.Event()
    loop = asyncio.get_running_loop()
    for signum in (signal.SIGTERM, signal.SIGINT):
        loop.add_signal_handler(signum, stopped.set)
    async with server:
        await stopped.wait()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--bind', required=True)
    parser.add_argument('--port', type=int, required=True)
    parser.add_argument('--upstream-host', required=True)
    parser.add_argument('--upstream-port', type=int, required=True)
    logging.basicConfig(level=logging.INFO, format='%(asctime)s %(message)s')
    asyncio.run(main(parser.parse_args()))
