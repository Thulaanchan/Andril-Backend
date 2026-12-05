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

    def test_complete_flow_and_duplicate_denials(self):
        ids = [str(__import__('uuid').uuid4()) for _ in range(7)]
        offer = dict(conversationId=ids[0], operationId=ids[1], revision=ids[2],
                     sessionEpoch=ids[3], moduleEpoch=ids[4],
                     noticeRevision='social-contextual-ai-notice-v1', state='AwaitingConsent', outcome='Offered')
        next_offer = {**offer, 'operationId': ids[5]}
        last_offer = {**offer, 'operationId': ids[6]}
        results = [{}, offer, {**offer, 'outcome': 'AlreadyRecorded'}, offer, {},
                   {'state': 'Declined'}, next_offer, {'state': 'GrantedUnused'}, {},
                   {'kind': 'mock', 'content': '[MOCK] Social AI test response. synthetic'}, {},
                   last_offer, {'state': 'GrantedUnused'}, {'outcome': 'Withdrawn', 'state': 'Revoked'},
                   {'state': 'Revoked'}, {}]
        class Scripted(probe.Client):
            def call(self, name, path, payload=None, identity='owner', expected=(200,)):
                self.steps.append((name, path, identity, expected))
                return results.pop(0)
        client = Scripted('https://stage.example', 'a', 'b')
        client.run()
        self.assertEqual(results, [])
        self.assertIn(('foreign mock denied', '/mock/evaluate', 'foreign', (403, 409)), client.steps)
        self.assertIn(('withdrawn mock denied', '/mock/evaluate', 'owner', (403, 409)), client.steps)

    def test_refuses_redirects(self):
        self.assertIsNone(probe.NoRedirect().redirect_request(None, None, 302, '', {}, 'https://other.example'))

if __name__ == '__main__':
    unittest.main()
