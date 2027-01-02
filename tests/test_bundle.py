from pathlib import Path
import tarfile
import tempfile
import unittest

from scripts.bundle import permissions, publishable_credential


class ServicePackagingTests(unittest.TestCase):
    def test_client_service_has_no_host_dependency(self):
        unit = Path('deploy/exitlink.service').read_text(encoding='utf-8')
        self.assertNotIn('LoadCredential', unit)
        self.assertNotIn('AccountVerifyKeyFile', unit)
        self.assertNotIn('exitlink-account-verify.cred', unit)

    def test_rejects_gateway_and_operator_material(self):
        for name in ['secret.key', 'client.elv', 'host.cred', 'host.CRED', 'transport.pem', 'tls.pfx',
                     'account-verify.sealed', 'lib/ExitLink.AccountGateway.dll', 'ExitLink.AccountGateway']:
            with self.subTest(name=name), self.assertRaises(ValueError):
                permissions(tarfile.TarInfo(name))
        self.assertEqual(permissions(tarfile.TarInfo('ExitLink.Commercial.Policy.dll')).mode, 0o644)

    def test_only_explicit_distribution_envelopes_are_accepted(self):
        self.assertIsNone(publishable_credential(None))
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder, 'test.publishable.elv')
            envelope = b'ELV1' + bytes(61)
            for content in (bytes(80), envelope[:-1], b'ELV1' + bytes(573)):
                path.write_bytes(content)
                with self.assertRaises(ValueError):
                    publishable_credential(path)
            path.write_bytes(envelope)
            self.assertEqual(envelope, publishable_credential(path))
            operator = path.with_name('operator.elv')
            operator.write_bytes(envelope)
            with self.assertRaises(ValueError):
                publishable_credential(operator)
