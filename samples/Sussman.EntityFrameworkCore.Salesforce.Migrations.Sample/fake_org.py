"""A fake org for the sample: applies Metadata API deployments to a JSON file (python fake_org.py <state.json> [port])."""
import email, io, json, os, re, sys, urllib.parse, zipfile
import xml.etree.ElementTree as ET
from email.policy import HTTP
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PATH, PORT = sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 5987
NS = '{http://soap.sforce.com/2006/04/metadata}'
STANDARD = ['Account', 'Contact']
deployments = {}


def load():
    if os.path.exists(PATH):
        return json.load(open(PATH))
    return {'objects': {o: {} for o in STANDARD}, 'records': {}, 'permissionSets': {}, 'assigned': [], 'log': []}


def text(element, name):
    child = element.find(NS + name)
    return None if child is None else child.text


def deploy(files, check_only):
    """Validates and applies, all or nothing, as rollbackOnError does."""
    state, failures = load(), []
    fail = lambda t, n, p: failures.append({'componentType': t, 'fullName': n, 'problem': p})
    listed = {(t.find(NS + 'name').text, m.text) for t in ET.fromstring(files['package.xml']).findall(NS + 'types') for m in t.findall(NS + 'members')}
    for path in [p for p in files if p.startswith('objects/')]:
        name, root = path[8:-7], ET.fromstring(files[path])
        if ('CustomObject', name) in listed:
            if root.find(NS + 'label') is None:
                fail('CustomObject', name, 'Required field is missing: label')
            state['objects'].setdefault(name, {})
        elif name not in state['objects']:
            fail('CustomObject', name, f'no CustomObject named {name} found')
            continue
        for field in root.findall(NS + 'fields'):
            full = f"{name}.{text(field, 'fullName')}"
            if ('CustomObject', name) not in listed and ('CustomField', full) not in listed:
                fail('CustomField', full, 'not in package.xml')
            state['objects'][name][text(field, 'fullName')] = {c.tag.replace(NS, ''): c.text for c in field if c.text and c.text.strip()}
    for name, fields in state['objects'].items():
        for field, definition in fields.items():
            if definition.get('referenceTo') not in (None, *state['objects']):
                fail('CustomField', f'{name}.{field}', 'referenceTo value does not resolve to a valid sObject type')
    for path in [p for p in files if p.startswith('customMetadata/')]:
        values = {text(v, 'field'): text(v, 'value') for v in ET.fromstring(files[path]).findall(NS + 'values')}
        state['records'][path[15:-3]] = values
    if 'destructiveChangesPost.xml' in files:
        for types in ET.fromstring(files['destructiveChangesPost.xml']).findall(NS + 'types'):
            kind = types.find(NS + 'name').text
            for member in types.findall(NS + 'members'):
                if kind == 'CustomObject':
                    state['objects'].pop(member.text, None)
                elif kind == 'CustomField':
                    state['objects'].get(member.text.split('.')[0], {}).pop(member.text.split('.')[1], None)
                elif kind == 'CustomMetadata':
                    state['records'].pop(member.text, None)
    for path in [p for p in files if p.startswith('permissionsets/')]:
        root = ET.fromstring(files[path])
        for grant in root.findall(NS + 'fieldPermissions'):
            name, field = text(grant, 'field').split('.')
            if field not in state['objects'].get(name, {}):
                fail('PermissionSet', path[15:-14], f'In field: field - no CustomField named {name}.{field} found')
        state['permissionSets'][path[15:-14]] = [text(g, 'field') for g in root.findall(NS + 'fieldPermissions')]
    if os.path.exists(PATH + '.fail'):
        fail('CustomField', 'EfDemoProject__c.Code__c', 'Simulated failure')
    if not failures and not check_only:
        state['log'].append(sorted(files))
        json.dump(state, open(PATH, 'w'), indent=1)
    return failures


def query(soql):
    state = load()
    where = re.search(r"= '([^']+)'", soql)
    if 'FROM Organization' in soql:
        return [{'Id': '00D000000000001AAA', 'IsSandbox': False, 'OrganizationType': 'Developer Edition'}]
    if 'FROM EntityDefinition' in soql:
        return [{'QualifiedApiName': n} for n in state['objects'] if n == where.group(1)]
    if 'FROM EFMigrationsHistory__mdt' in soql:
        return [{'DeveloperName': k.split('.')[1], **v} for k, v in sorted(state['records'].items())]
    if 'FROM PermissionSetAssignment' in soql:
        return [{'Id': '0Pa1'}] if state['assigned'] else []
    if 'FROM PermissionSet' in soql:
        return [{'Id': '0PS1'}] if where.group(1) in state['permissionSets'] else []
    raise ValueError(soql)


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *args):
        pass

    def reply(self, body, status=200):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def body(self):
        if self.headers.get('Transfer-Encoding') == 'chunked':
            data = b''
            while (size := int(self.rfile.readline(), 16)) > 0:
                data += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
            return data
        return self.rfile.read(int(self.headers.get('Content-Length', 0)))

    def do_GET(self):
        url = urllib.parse.urlparse(self.path)
        if '/deployRequest/' in url.path:
            failures = deployments[url.path.rsplit('/', 1)[1]]
            return self.reply({'deployResult': {'status': 'Failed' if failures else 'Succeeded', 'done': True, 'details': {'componentFailures': failures}}})
        if url.path.endswith('/userinfo'):
            return self.reply({'user_id': '005000000000001AAA', 'sub': 'x/005000000000001AAA'})
        try:
            records = query(urllib.parse.parse_qs(url.query)['q'][0])
            self.reply({'totalSize': len(records), 'done': True, 'records': records})
        except (KeyError, ValueError) as error:
            print('unexpected', self.path, error, flush=True)
            self.reply([{'errorCode': 'INVALID_TYPE', 'message': str(error)}], 400)

    def do_POST(self):
        body = self.body()
        if self.path.endswith('/token'):
            return self.reply({'access_token': 'fake', 'instance_url': f'http://localhost:{PORT}', 'token_type': 'Bearer', 'issued_at': '0'})
        if self.path.endswith('/metadata/deployRequest'):
            message = email.message_from_bytes(b'Content-Type: ' + self.headers['Content-Type'].encode() + b'\r\n\r\n' + body, policy=HTTP)
            parts = {p.get_param('name', header='content-disposition'): p.get_payload(decode=True) for p in message.iter_parts()}
            archive = zipfile.ZipFile(io.BytesIO(parts['file']))
            check_only = json.loads(parts['json'])['deployOptions']['checkOnly']
            key = f'0Af{len(deployments) + 1:012d}'
            deployments[key] = deploy({n: archive.read(n).decode() for n in archive.namelist()}, check_only)
            print('deployment', key, 'checkOnly' if check_only else '', deployments[key] or 'ok', flush=True)
            return self.reply({'id': key}, 201)
        if self.path.endswith('/sobjects/PermissionSetAssignment'):
            state = load()
            state['assigned'].append(json.loads(body))
            json.dump(state, open(PATH, 'w'), indent=1)
            return self.reply({'id': '0Pa1', 'success': True, 'errors': []}, 201)
        print('unexpected POST', self.path, flush=True)
        self.reply([{'errorCode': 'NOT_FOUND', 'message': self.path}], 404)


ThreadingHTTPServer(('localhost', PORT), Handler).serve_forever()
