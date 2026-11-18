// Launches an isolated VS Code (its own settings and no other extensions) with this extension loaded
// and runs test/vscode/index.js inside it.
// Usage: node test/vscode/run.mjs <path to Code executable> <s&box install folder>
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..', '..');
const [code, sbox] = process.argv.slice(2);
if (!code || !sbox) {
	console.error('Usage: node test/vscode/run.mjs <path to Code executable> <s&box install folder>');
	process.exit(2);
}

const profile = mkdtempSync(join(tmpdir(), 'sbox-csx-vscode-'));
mkdirSync(join(profile, 'data', 'User'), { recursive: true });
writeFileSync(join(profile, 'data', 'User', 'settings.json'), JSON.stringify({
	'sboxCsx.sboxPath': sbox,
	'security.workspace.trust.enabled': false,
	'telemetry.telemetryLevel': 'off',
	'update.mode': 'none',
}));

// A shell that itself runs under Electron would make Code start as plain Node.
const env = { ...process.env };
delete env.ELECTRON_RUN_AS_NODE;

const child = spawn(code, [
	join(root, 'test-fixtures'),
	`--extensionDevelopmentPath=${root}`,
	`--extensionTestsPath=${join(here, 'index.js')}`,
	`--user-data-dir=${join(profile, 'data')}`,
	`--extensions-dir=${join(profile, 'extensions')}`,
	'--disable-workspace-trust',
	'--skip-welcome',
	'--skip-release-notes',
	'--disable-gpu',
], { stdio: 'inherit', env });

child.on('exit', (exitCode) => {
	try { rmSync(profile, { recursive: true, force: true }); } catch { /* still releasing files */ }
	console.log(exitCode === 0 ? 'VS Code integration test passed.' : `VS Code integration test failed (exit ${exitCode}).`);
	process.exit(exitCode ?? 1);
});
