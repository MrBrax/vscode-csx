// End-to-end smoke test: drives the language server over stdio the way VS Code does.
// Usage: node test/lsp-smoke.mjs <s&box managed dir>   (or set SBOX_MANAGED)
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, copyFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const managed = process.argv[2] ?? process.env.SBOX_MANAGED;
if (!managed) {
	console.error('Pass the s&box bin/managed directory as an argument or in SBOX_MANAGED.');
	process.exit(2);
}

const dll = [join(root, 'server-bin', 'SboxCsx.LanguageServer.dll'), join(root, 'server', 'bin', 'Debug', 'net11.0', 'SboxCsx.LanguageServer.dll')]
	.find((path) => { try { readFileSync(path); return true; } catch { return false; } });
// The fixture workspace's compiled game code, which the server loads like a project's own, and the
// published game that the script-only addon in it extends.
for (const project of [join('test-fixtures', 'Code', 'Fixtures.Game.csproj'), join('test', 'parent-package', 'Parent.csproj')]) {
	if (spawnSync('dotnet', ['build', join(root, project), '--nologo', '-v', 'q'], { stdio: 'inherit' }).status !== 0) {
		console.error(`Could not build ${project}.`);
		process.exit(2);
	}
}

// A stand-in install that links to the real engine, so the test can have its own download cache.
const install = mkdtempSync(join(tmpdir(), 'sbox-csx-install-'));
const links = [];
const link = (target, path) => { mkdirSync(dirname(path), { recursive: true }); symlinkSync(target, path, 'junction'); links.push(path); };
link(resolve(managed), join(install, 'bin', 'managed'));
const addons = resolve(managed, '..', '..', 'addons');
if (existsSync(addons)) link(addons, join(install, 'addons'));
const downloads = join(install, 'download', 'assets', '_bin');
mkdirSync(downloads, { recursive: true });
copyFileSync(join(root, 'test', 'parent-package', 'bin', 'package.fixtures.parent_game.dll'), join(downloads, 'package_fixtures_parent_game.1a2b3c.dll'));
// A newer but damaged download must not hide the good one.
writeFileSync(join(downloads, 'package_fixtures_parent_game.4d5e6f.dll'), 'not an assembly');
process.on('exit', () => {
	// Take the links out first: a recursive delete must never get the chance to follow one into the real install.
	for (const path of links) unlinkSync(path);
	if (!links.some((path) => existsSync(path))) rmSync(install, { recursive: true, force: true });
});

const server = spawn('dotnet', [dll, '--managed', join(install, 'bin', 'managed')], { stdio: ['pipe', 'pipe', 'inherit'] });

let buffer = Buffer.alloc(0);
const pending = new Map();
const diagnostics = new Map();
const waiters = [];
let nextId = 1;

server.stdout.on('data', (chunk) => {
	buffer = Buffer.concat([buffer, chunk]);
	while (true) {
		const headerEnd = buffer.indexOf('\r\n\r\n');
		if (headerEnd < 0) return;
		const length = Number(/Content-Length: (\d+)/i.exec(buffer.subarray(0, headerEnd).toString())[1]);
		if (buffer.length < headerEnd + 4 + length) return;
		const message = JSON.parse(buffer.subarray(headerEnd + 4, headerEnd + 4 + length).toString());
		buffer = buffer.subarray(headerEnd + 4 + length);
		if (message.id !== undefined && pending.has(message.id)) {
			const { resolve, reject } = pending.get(message.id);
			pending.delete(message.id);
			message.error ? reject(new Error(message.error.message)) : resolve(message.result);
		} else if (message.method === 'textDocument/publishDiagnostics') {
			diagnostics.set(message.params.uri, message.params.diagnostics);
			waiters.splice(0).forEach((wake) => wake());
		} else if (message.method === 'window/logMessage') {
			console.log(`  [server] ${message.params.message}`);
		}
	}
});

function send(message) {
	const body = Buffer.from(JSON.stringify({ jsonrpc: '2.0', ...message }));
	server.stdin.write(`Content-Length: ${body.length}\r\n\r\n`);
	server.stdin.write(body);
}
const request = (method, params) => new Promise((resolve, reject) => {
	const id = nextId++;
	pending.set(id, { resolve, reject });
	send({ id, method, params });
});
const notify = (method, params) => send({ method, params });

async function diagnosticsFor(uri, predicate, what) {
	const deadline = Date.now() + 30000;
	while (!(diagnostics.has(uri) && predicate(diagnostics.get(uri)))) {
		if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}; last: ${JSON.stringify(diagnostics.get(uri))}`);
		await new Promise((wake) => { waiters.push(wake); setTimeout(wake, 500); });
	}
	return diagnostics.get(uri);
}

/** Opens a document whose text contains a single "|" caret marker; returns its URI and caret position. */
function open(name, marked, version = 1) {
	const uri = pathToFileURL(join(root, 'test-fixtures', 'scripts', name)).href;
	const offset = marked.indexOf('|');
	const text = offset < 0 ? marked : marked.slice(0, offset) + marked.slice(offset + 1);
	const before = text.slice(0, Math.max(0, offset)).split('\n');
	const position = { line: before.length - 1, character: before[before.length - 1].length };
	if (version === 1) notify('textDocument/didOpen', { textDocument: { uri, languageId: 'sbox-csx', version, text } });
	else notify('textDocument/didChange', { textDocument: { uri, version }, contentChanges: [{ text }] });
	return { uri, position, textDocument: { uri } };
}

try {
	const workspace = pathToFileURL(join(root, 'test-fixtures')).href;
	const init = await request('initialize', { processId: process.pid, rootUri: workspace, workspaceFolders: [{ uri: workspace, name: 'fixtures' }], capabilities: {} });
	assert.ok(init.capabilities.completionProvider, 'completion capability');
	notify('initialized', {});

	// A script-only addon sees its parent package's types, though the editor wrote no .sbox/bin for it (issue 6).
	const laser = open(join('..', 'script-addon', 'Assets', 'laser.csx'), 'public class Laser : ParentWeapon\n{\n\tpublic override void Fire() { this.Am|mo -= 1; }\n}\n');
	const parentHover = await request('textDocument/hover', laser);
	console.log('parent package hover:', JSON.stringify(parentHover?.contents.value ?? null));
	assert.match(parentHover?.contents.value ?? '', /int Ammo/);
	await new Promise((wake) => setTimeout(wake, 1000));
	assert.deepEqual(diagnostics.get(laser.uri) ?? [], [], 'a class derived from the parent package is clean');
	notify('textDocument/didClose', { textDocument: { uri: laser.uri } });

	// Member completion on an engine type, inside a component declared in a script.
	let doc = open('scratch.csx', 'public class Scratch : Component\n{\n\tprotected override void OnUpdate()\n\t{\n\t\tvar p = WorldPosition;\n\t\tp.Nor|\n\t}\n}\n');
	let completion = await request('textDocument/completion', doc);
	let labels = completion.items.map((item) => item.label);
	console.log('member completion:', labels.join(', '));
	assert.ok(labels.includes('Normal'), 'Vector3.Normal is suggested');
	assert.equal(completion.items.find((item) => item.label === 'Normal').textEdit.newText, 'Normal');

	// Members used without "this." inside a component: a bare name, a receiver that is also a type name,
	// parameter help and hover.
	const inComponent = (body) => `public class Scratch : Component\n{\n\tprotected override void OnUpdate()\n\t{\n${body}\n\t}\n}\n`;
	doc = open('scratch.csx', inComponent('\t\tWorldPos|'), 2);
	completion = await request('textDocument/completion', doc);
	labels = completion.items.map((item) => item.label);
	console.log('implicit-this completion:', labels.slice(0, 6).join(', '));
	assert.equal(labels[0], 'WorldPosition', 'inherited member is suggested first for a bare name');
	assert.deepEqual(completion.items[0].textEdit.range, { start: { line: 4, character: 2 }, end: { line: 4, character: 10 } });

	doc = open('scratch.csx', inComponent('\t\tGameObject.Na|;\n\t\tvar after = 1;'), 2);
	completion = await request('textDocument/completion', doc);
	labels = completion.items.map((item) => item.label);
	console.log('property-over-type completion:', labels.join(', '));
	assert.ok(labels.includes('Name'), 'GameObject.Name resolves through the component property');
	assert.deepEqual(completion.items.find((item) => item.label === 'Name').textEdit.range, { start: { line: 4, character: 13 }, end: { line: 4, character: 15 } });

	doc = open('scratch.csx', inComponent('\t\tDestroyGameObject(|);'), 2);
	let implicitSignature = await request('textDocument/signatureHelp', doc);
	assert.match(implicitSignature.signatures[0].label, /DestroyGameObject\(\)/);

	doc = open('scratch.csx', inComponent('\t\tWorldRot|ation *= Rotation.FromYaw( Time.Delta );'), 2);
	let implicitHover = await request('textDocument/hover', doc);
	console.log('implicit-this hover:', JSON.stringify(implicitHover.contents.value));
	assert.match(implicitHover.contents.value, /Rotation WorldRotation/);
	assert.deepEqual(implicitHover.range, { start: { line: 4, character: 2 }, end: { line: 4, character: 15 } });

	// A dangling "value." with more code on the following line still completes members.
	doc = open('scratch.csx', 'var p = Vector3.Up;\np.|\nvar g = 1;\n', 2);
	completion = await request('textDocument/completion', doc);
	labels = completion.items.map((item) => item.label);
	assert.ok(labels.includes('Normal') && !labels.includes('GameObject'), 'dangling member access lists members, not types');

	// Type completion, with documentation from the engine.
	doc = open('scratch.csx', 'var x = new GameOb|', 2);
	completion = await request('textDocument/completion', doc);
	const gameObject = completion.items.find((item) => item.label === 'GameObject');
	console.log('type completion:', completion.items.map((item) => item.label).join(', '));
	assert.ok(gameObject, 'GameObject is suggested');
	assert.match(gameObject.documentation.value, /scene/i);
	assert.ok(!/<[a-z]/i.test(gameObject.documentation.value), 'documentation has no HTML tags');

	// Hover and signature help.
	doc = open('scratch.csx', 'var r = Rotation.FromYaw( 1|0 );', 3);
	const signature = await request('textDocument/signatureHelp', doc);
	console.log('signature:', signature.signatures.map((entry) => entry.label).join(' | '));
	assert.match(signature.signatures[0].label, /FromYaw\(float yaw\)/);
	assert.equal(signature.activeParameter, 0);

	doc = open('scratch.csx', 'var r = Rotation.From|Yaw( 10 );', 4);
	const hover = await request('textDocument/hover', doc);
	console.log('hover:', JSON.stringify(hover.contents.value));
	assert.match(hover.contents.value, /FromYaw/);

	// A function declared in another file resolves, and go-to-definition finds it there.
	doc = open('scratch.csx', 'var limit = GetRound|Limit();\nLog.Info( limit );\n', 5);
	const definition = await request('textDocument/definition', doc);
	console.log('definition:', JSON.stringify(definition));
	assert.equal(definition.length, 1);
	assert.match(definition[0].uri, /rules\.csx$/);
	assert.deepEqual(definition[0].range.start, { line: 0, character: 4 });
	// The server only reports a file once it has something to say, so a clean file stays silent.
	await new Promise((wake) => setTimeout(wake, 1500));
	assert.deepEqual(diagnostics.get(doc.uri) ?? [], [], 'a clean file has no diagnostics');
	let found;

	// Real compile errors come from Breen with its own codes.
	doc = open('scratch.csx', 'var v = Vector3.Nope;\n', 6);
	found = await diagnosticsFor(doc.uri, (list) => list.some((entry) => entry.code === 'SCR_BIND'), 'a binding error');
	console.log('error:', found[0].message);
	assert.equal(found[0].severity, 1);
	assert.deepEqual(found[0].range.start, { line: 0, character: 8 });

	// Syntax errors too.
	doc = open('scratch.csx', 'int Broken( { return 1 }\n', 7);
	found = await diagnosticsFor(doc.uri, (list) => list.some((entry) => /^CS\d+/.test(entry.code)), 'a syntax error');
	console.log('syntax:', found.map((entry) => `${entry.code} ${entry.message}`).join('; '));

	// Unknown names are flagged, since a script file has no inputs.
	doc = open('scratch.csx', 'Undefined.Call();\n', 8);
	found = await diagnosticsFor(doc.uri, (list) => list.some((entry) => entry.code === 'unresolved-name'), 'an unresolved name warning');
	assert.equal(found[0].severity, 2);

	// Outline.
	doc = open('scratch.csx', 'enum Mode { Idle, Run }\nclass Thing : Component\n{\n\t[Property] public float Speed { get; set; }\n\tint count;\n\tvoid Go( int a ) { }\n}\nint Helper() { return 1; }\nvar top = 3;\n', 9);
	const symbols = await request('textDocument/documentSymbol', doc);
	const outline = symbols.map((symbol) => `${symbol.name}[${(symbol.children ?? []).map((child) => child.name).join(',')}]`).join(' ');
	console.log('outline:', outline);
	assert.equal(outline, 'Mode[Idle,Run] Thing[Speed,count,Go] Helper[] top[]');

	// A nested type whose short name another loaded type also nests: the engine's Component.IPressable.Event
	// beside the fixture project's Fireworks.Event. Qualified, it analyzes cleanly instead of failing the whole file.
	const reachText = 'float ReachFrom( Component.IPressable.Ev|ent touch, Vector3 target )\n{\n\tif ( !touch.Ray.HasValue ) return -1f;\n\treturn touch.Ray.Value.Position.Distance( target );\n}\n';
	let reach = open('reach.csx', reachText);
	await new Promise((wake) => setTimeout(wake, 1500));
	assert.deepEqual(diagnostics.get(reach.uri) ?? [], [], 'IPressable.Event analyzes cleanly beside Fireworks.Event');
	const nestedHover = await request('textDocument/hover', reach);
	console.log('nested type hover:', JSON.stringify(nestedHover?.contents.value ?? null));
	// Bare, the name is genuinely ambiguous: reported where it is written, without failing the analysis.
	reach = open('reach.csx', reachText.replace('Component.IPressable.Ev|ent', 'Event'), 2);
	const ambiguous = await diagnosticsFor(reach.uri, (list) => list.some((entry) => entry.code === 'SCR_TYPE_AMBIGUOUS'), 'an error for an ambiguous bare type name');
	assert.ok(!ambiguous.some((entry) => entry.code === 'analysis-failed'), 'the ambiguity does not stop analysis');
	const marked = ambiguous.find((entry) => entry.code === 'SCR_TYPE_AMBIGUOUS');
	assert.deepEqual(marked.range, { start: { line: 0, character: 17 }, end: { line: 0, character: 22 } });
	console.log('ambiguous type:', marked.message);
	notify('textDocument/didClose', { textDocument: { uri: reach.uri } });

	// Declarations typed in an open file become visible to other files without saving.
	found = await diagnosticsFor(doc.uri, (list) => list.length === 0, 'the outline document to be clean');
	const other = pathToFileURL(join(root, 'test-fixtures', 'scripts', 'other.csx')).href;
	notify('textDocument/didOpen', { textDocument: { uri: other, languageId: 'sbox-csx', version: 1, text: 'var thing = new Thing();\nthing.Speed = Helper();\nMode mode = Mode.Run;\n' } });
	await new Promise((wake) => setTimeout(wake, 1500));
	assert.deepEqual(diagnostics.get(other) ?? [], [], 'cross-file use of an unsaved declaration is clean');
	const cross = await request('textDocument/hover', { textDocument: { uri: other }, position: { line: 1, character: 8 } });
	console.log('cross-file hover:', JSON.stringify(cross?.contents.value));
	assert.match(cross.contents.value, /Speed/);

	// A class deriving from one in another file (issue 7), opened before its base exists.
	const pillText = (name) => `public class ${name} : Component\n{\n\t[Property] public float Strength { get; set; } = 1f;\n\tprotected int uses;\n\tpublic virtual void Use() { uses++; }\n}\n`;
	const derived = open('scientist-pill.csx', 'public class ScientistPill : Pill\n{\n\tpublic override void Use()\n\t{\n\t\tbase.Use();\n\t\tthis.uses++;\n\t\tthis.Stren|gth = 2f;\n\t}\n}\n');
	await diagnosticsFor(derived.uri, (list) => list.some((entry) => entry.severity === 1), 'an error for a missing base class');
	let pill = open('pill.csx', pillText('Pill'));
	await diagnosticsFor(derived.uri, (list) => list.length === 0, 'a class derived from another file\'s class to be clean');
	assert.deepEqual(diagnostics.get(pill.uri) ?? [], [], 'the base class is clean');
	const inherited = await request('textDocument/hover', derived);
	console.log('inherited script member hover:', JSON.stringify(inherited?.contents.value ?? null));
	assert.match(inherited.contents.value, /float Strength/);
	// Changing, renaming and restoring the base is followed: no stale copy of it stays in the catalog.
	pill = open('pill.csx', pillText('Pill').replace('Strength', 'Potency'), 2);
	await diagnosticsFor(derived.uri, (list) => list.some((entry) => entry.severity === 1), 'an error for a renamed base member');
	pill = open('pill.csx', pillText('Pill'), 3);
	await diagnosticsFor(derived.uri, (list) => list.length === 0, 'the restored base member to resolve');
	pill = open('pill.csx', pillText('Tablet'), 4);
	await diagnosticsFor(derived.uri, (list) => list.some((entry) => entry.severity === 1), 'an error for a renamed base class');
	pill = open('pill.csx', pillText('Pill'), 5);
	await diagnosticsFor(derived.uri, (list) => list.length === 0, 'the restored base class to resolve');
	const typed = open('pill-user.csx', 'var pill = new Scientist|');
	const pillTypes = (await request('textDocument/completion', typed)).items.filter((item) => item.label === 'ScientistPill');
	console.log('script type completion:', JSON.stringify(pillTypes.map((item) => item.detail)));
	assert.equal(pillTypes.length, 1, 'a script type is suggested once');
	assert.doesNotMatch(pillTypes[0].detail, /overload/, 'a script type is not counted twice');
	for (const { uri } of [typed, derived, pill]) notify('textDocument/didClose', { textDocument: { uri } });
	notify('textDocument/didClose', { textDocument: { uri: other } });
	notify('textDocument/didClose', { textDocument: { uri: doc.uri } });
	await request('shutdown', null);
	notify('exit', null);
	const code = await new Promise((done) => server.on('exit', done));
	assert.equal(code, 0, 'clean exit');
	console.log('\nAll language server checks passed.');
} catch (error) {
	console.error('\nFAILED:', error);
	server.kill();
	process.exit(1);
}
