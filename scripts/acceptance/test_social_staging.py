import importlib.util
import io
import json
import pathlib
import unittest
import urllib.error

spec = importlib.util.spec_from_file_location('probe', pathlib.Path(__file__).with_name('social_staging.py'))
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)

class Response(io.BytesIO):
    def __init__(self, status, body=b'{}'):
        super().__init__(body)
        self.status = status

class Opener:
    def __init__(self, status=200, body=b'{}'):
        self.status, self.body, self.requests = status, body, []
    def open(self, request, timeout):
        self.requests.append(request)
        return Response(self.status, self.body)

class TestProbe(unittest.TestCase):
    def test_configuration_rejects_unsafe_targets_and_missing_identities(self):
        env = {'ANDRIL_STAGING_API_URL': 'https://stage.example', 'ANDRIL_ISOLATED_TARGET': 'https://stage.example', 'ANDRIL_STAGING_OWNER_TOKEN': 'a', 'ANDRIL_STAGING_FOREIGN_TOKEN': 'b'}
        self.assertEqual(probe.configuration(env)[0], 'https://stage.example')
        for value in ('http://stage.example', 'https://user:pass@stage.example', 'https://stage.example/path', 'https://other.example'):
            with self.subTest(value=value), self.assertRaises(probe.Failure):
                probe.configuration({**env, 'ANDRIL_STAGING_API_URL': value})
        with self.assertRaises(probe.Failure):
            probe.configuration({**env, 'ANDRIL_STAGING_FOREIGN_TOKEN': 'a'})

    def test_request_denials_and_redaction(self):
        opener = Opener(403, b'secret response')
        client = probe.Client('https://stage.example', 'secret-owner', 'secret-foreign', opener)
        self.assertEqual(client.call('denied', '/mock/evaluate', {}, 'foreign', (403,)), {})
        self.assertNotIn('secret', json.dumps(client.steps))
        self.assertEqual(opener.requests[0].get_header('Authorization'), 'Bearer secret-foreign')
        with self.assertRaises(probe.Failure):
            client.call('unexpected', '/mock/evaluate', {}, expected=(200,))

    def test_invalid_or_oversized_json_fails(self):
        for body in (b'not json', b'[]', b'x' * 65537):
            with self.subTest(size=len(body)), self.assertRaises(probe.Failure):
                probe.Client('https://stage.example', 'a', 'b', Opener(200, body)).call('read', '/context/recover')

    def test_refuses_redirects(self):
        self.assertIsNone(probe.NoRedirect().redirect_request(None, None, 302, '', {}, 'https://other.example'))

if __name__ == '__main__':
    unittest.main()
