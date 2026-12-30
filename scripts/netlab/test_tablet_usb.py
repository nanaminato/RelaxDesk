import asyncio
import unittest
from unittest.mock import AsyncMock, call, patch

from tablet_usb import tablet_usb


class TabletBridgeTests(unittest.IsolatedAsyncioTestCase):
    async def test_busy_port_rolls_back_only_our_first_reverse(self):
        with patch("tablet_usb.reverse", side_effect=[None, RuntimeError("busy"), None]) as reverse:
            with self.assertRaisesRegex(RuntimeError, "busy"):
                async with tablet_usb(None, None, None):
                    self.fail("Unexpected bridge")
            self.assertEqual(reverse.await_count, 3)
            self.assertEqual(reverse.await_args_list[0].args[:2], ("--no-rebind", "tcp:48200"))
            self.assertEqual(reverse.await_args_list[1].args[:2], ("--no-rebind", "tcp:48201"))
            self.assertEqual(reverse.await_args_list[2], call("--remove", "tcp:48200"))

    async def test_bad_ticket_never_opens_remote_socket_and_cleanup_survives_failure(self):
        with patch("tablet_usb.reverse", new_callable=AsyncMock) as reverse:
            with self.assertRaisesRegex(RuntimeError, "failed run"):
                async with tablet_usb(None, None, None) as token:
                    port = int(reverse.await_args_list[1].args[-1].split(":")[1])
                    reader, writer = await asyncio.open_connection("127.0.0.1", port)
                    try:
                        writer.write(bytes(x ^ 1 for x in bytes.fromhex(token)))
                        await writer.drain()
                        self.assertEqual(await asyncio.wait_for(reader.read(1), 2), b"")
                    finally:
                        writer.close()
                        await writer.wait_closed()
                    raise RuntimeError("failed run")
            self.assertEqual(reverse.await_args_list[-2:], [
                call("--remove", "tcp:48201"), call("--remove", "tcp:48200")])
