#!/usr/bin/env python3
"""Fail-closed, redacted Social self-context HTTP probe for an isolated environment.

Requires an independently verified target and migration attestation; see README.
"""
import json
import os
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

PREFIX = '/api/v1/social/ai/contextual'

class Failure(Exception):
    pass

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None

class Client:
    def __init__(self, base, token, foreign, opener=None):
        self.base, self.token, self.foreign = base, token, foreign
        self.opener = opener or urllib.request.build_opener(NoRedirect(), urllib.request.HTTPSHandler(context=ssl.create_default_context()))
        self.steps = []

    def call(self, name, path, payload=None, identity='owner', expected=(200,)):
        headers = {'Accept': 'application/json'}
        token = {'owner': self.token, 'foreign': self.foreign, 'anonymous': None}[identity]
        if token:
            headers['Authorization'] = 'Bearer ' + token
        body = None if payload is None else json.dumps(payload).encode()
        if body is not None:
            headers['Content-Type'] = 'application/json'
        req = urllib.request.Request(self.base + PREFIX + path, data=body, headers=headers)
        try:
            response = self.opener.open(req, timeout=15)
        except urllib.error.HTTPError as error:
            response = error
        except (OSError, ValueError):
            raise Failure(name + ': transport failure') from None
        with response:
            status = response.status
            raw = response.read(65537)
        if len(raw) > 65536 or status not in expected:
            raise Failure(name + ': unexpected response')
        self.steps.append({'check': name, 'status': status})
        if status != 200:
            return {}
        try:
            result = json.loads(raw)
        except (ValueError, UnicodeDecodeError):
            raise Failure(name + ': invalid JSON') from None
        if not isinstance(result, dict):
            raise Failure(name + ': invalid response')
        return result

    def require(self, condition, name):
        if not condition:
            raise Failure(name + ': assertion failed')

    def run(self):
        uid = lambda: str(uuid.uuid4())
        acquire = {'requestId': uid()}
        self.call('anonymous denied', '/context/acquire', acquire, 'anonymous', (401,))
        offer = self.call('acquire', '/context/acquire', acquire)
        self.require(offer.get('state') == 'AwaitingConsent' and offer.get('outcome') == 'Offered', 'offer')
        for key in ('conversationId', 'operationId', 'revision', 'sessionEpoch', 'moduleEpoch'):
            try:
                self.require(uuid.UUID(offer[key]).int != 0, 'offer identifiers')
            except (KeyError, ValueError, TypeError, AttributeError):
                raise Failure('offer identifiers: invalid') from None
        self.require(offer.get('noticeRevision') == 'social-contextual-ai-notice-v1', 'notice')
        replay = self.call('acquisition replay', '/context/acquire', acquire)
        self.require(replay.get('outcome') == 'AlreadyRecorded' and replay.get('revision') == offer['revision'], 'replay')
        recovered = self.call('recover offer', '/context/recover')
        self.require(recovered.get('state') == 'AwaitingConsent' and recovered.get('operationId') == offer['operationId'], 'recovery')
        def decide(o, action):
            return {'requestId': uid(), 'conversationId': o['conversationId'], 'operationId': o['operationId'], 'offerRevision': o['revision'], 'noticeRevision': o['noticeRevision'], 'action': action}
        decline = decide(offer, 'not_now')
        self.call('foreign decision denied', '/consent/decision', decline, 'foreign', (403, 409))
        result = self.call('not now', '/consent/decision', decline)
        self.require(result.get('state') == 'Declined', 'not now')
        def continuation(previous):
            return self.call('continuation', '/context/acquire', {'requestId': uid(), 'previousConversationId': previous['conversationId'], 'previousOperationId': previous['operationId']})
        next_offer = continuation(offer)
        self.require(next_offer.get('state') == 'AwaitingConsent', 'continuation')
        grant = self.call('explicit allow', '/consent/decision', decide(next_offer, 'allow'))
        self.require(grant.get('state') == 'GrantedUnused', 'allow')
        selector = {k: next_offer[k] for k in ('conversationId', 'operationId')}
        self.call('foreign mock denied', '/mock/evaluate', selector, 'foreign', (403, 409))
        result = self.call('mock evaluation', '/mock/evaluate', selector)
        self.require(result.get('kind') == 'mock' and isinstance(result.get('content'), str) and result['content'].startswith('[MOCK] Social AI test response.'), 'mock')
        self.call('duplicate mock denied', '/mock/evaluate', selector, expected=(403, 409))
        withdrawal_offer = continuation(next_offer)
        grant = self.call('allow before withdrawal', '/consent/decision', decide(withdrawal_offer, 'allow'))
        self.require(grant.get('state') == 'GrantedUnused', 'withdrawal grant')
        withdrawal = {k: withdrawal_offer[k] for k in ('conversationId', 'operationId', 'sessionEpoch', 'moduleEpoch')}
        withdrawal.update(requestId=uid(), action='withdraw')
        result = self.call('withdraw', '/consent/apply', withdrawal)
        self.require(result.get('outcome') == 'Withdrawn' and result.get('state') == 'Revoked', 'withdraw')
        revoked = self.call('recover withdrawal', '/context/recover')
        self.require(revoked.get('state') == 'Revoked', 'withdrawal recovery')
        self.call('withdrawn mock denied', '/mock/evaluate', {k: withdrawal_offer[k] for k in ('conversationId', 'operationId')}, expected=(403, 409))


def configuration(env):
    base = env.get('ANDRIL_STAGING_API_URL', '')
    parsed = urllib.parse.urlsplit(base)
    if (parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password or
            parsed.path not in ('', '/') or parsed.query or parsed.fragment or base.rstrip('/') != env.get('ANDRIL_ISOLATED_TARGET', '').rstrip('/')):
        raise Failure('target: isolated HTTPS origin and exact target confirmation required')
    owner, foreign = env.get('ANDRIL_STAGING_OWNER_TOKEN', ''), env.get('ANDRIL_STAGING_FOREIGN_TOKEN', '')
    if not owner or not foreign or owner == foreign or any(c in owner + foreign for c in '\r\n'):
        raise Failure('identity: two distinct test bearer tokens required')
    return base.rstrip('/'), owner, foreign


def main():
    try:
        client = Client(*configuration(os.environ))
        client.run()
        print(json.dumps({'http': 'passed', 'checks': client.steps, 'migration': 'not verified by this probe', 'session_expiry_and_logout': 'not verified by this probe'}))
        return 0
    except (Failure, KeyError, TypeError) as error:
        print(json.dumps({'http': 'failed', 'reason': str(error) if isinstance(error, Failure) else 'invalid response'}))
        return 1

if __name__ == '__main__':
    sys.exit(main())
