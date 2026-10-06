#!/usr/bin/env python3
"""Python3.11+ unittest; isolated subprocess/control fakes, no Docker/model IO."""
import asyncio
import importlib.util
import json
from pathlib import Path
import struct
import unittest
from unittest.mock import AsyncMock, patch

spec = importlib.util.spec_from_file_location("code_mode_smoke", Path(__file__).with_name("test-codex-code-mode-host.py"))
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)


class Input:
    def write(self, data):
        pass

    async def drain(self):
        pass


class ExitedProcess:
    returncode = 1
    stdin = Input()

    def __init__(self, ready):
        self.stdout = asyncio.StreamReader()
        if ready:
            data = json.dumps({"type": "connection/ready", "selectedVersion": 1}).encode()
            self.stdout.feed_data(struct.pack("<I", len(data)) + data)
        self.stdout.feed_eof()

    async def wait(self):
        return self.returncode


class CleanupTests(unittest.IsolatedAsyncioTestCase):
    async def run_failure(self, scenario, ready=True):
        launched = []
        controls = []

        async def launch(*command, **options):
            launched.extend(command)
            return ExitedProcess(ready)

        async def control(docker, *arguments):
            controls.append(arguments)
            if arguments[0] == "rm":
                return (1 if scenario == "remove_failed" else 0), ""
            name = launched[launched.index("--name") + 1]
            nonce = launched[launched.index("--label") + 1].split("=", 1)[1]
            if scenario == "daemon_failed":
                return 1, ""
            if scenario == "absent":
                return 0, ""
            return 0, name + "|" + ("foreign-label" if scenario == "foreign" else nonce)

        with patch.object(smoke.asyncio, "create_subprocess_exec", AsyncMock(side_effect=launch)), \
                patch.object(smoke, "container_control", AsyncMock(side_effect=control)):
            with self.assertRaises(BaseExceptionGroup) as observed:
                await smoke.smoke(["docker", "run", "--rm", "-i", "--network", "none", "fixture-image"])
        errors = observed.exception.exceptions
        self.assertIsInstance(errors[0], asyncio.IncompleteReadError)
        return controls, errors

    async def test_already_exited_cli_does_not_skip_owned_container_removal(self):
        controls, errors = await self.run_failure("owned")
        self.assertEqual([command[0] for command in controls], ["container", "rm"])
        self.assertEqual(len(errors), 1)

    async def test_daemon_error_is_not_interpreted_as_absence(self):
        controls, errors = await self.run_failure("daemon_failed")
        self.assertEqual(len(controls), 1)
        self.assertIn("inspection is unconfirmed", str(errors[1]))

    async def test_foreign_label_is_never_removed(self):
        controls, errors = await self.run_failure("foreign")
        self.assertEqual(len(controls), 1)
        self.assertIn("no removal attempted", str(errors[1]))

    async def test_removal_failure_preserves_the_protocol_failure(self):
        controls, errors = await self.run_failure("remove_failed")
        self.assertEqual(len(controls), 2)
        self.assertIn("removal is unconfirmed", str(errors[1]))

    async def test_missing_container_after_unknown_creation_remains_unconfirmed(self):
        _, errors = await self.run_failure("absent", ready=False)
        self.assertIn("creation may still be unconfirmed", str(errors[1]))

    async def test_known_started_then_absent_has_no_fictitious_cleanup_failure(self):
        _, errors = await self.run_failure("absent")
        self.assertEqual(len(errors), 1)


if __name__ == "__main__":
    unittest.main()
