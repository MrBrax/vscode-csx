// Runs inside a VS Code extension host (see run.mjs). Checks the extension end to end in the real editor.
const assert = require('node:assert/strict');
const path = require('node:path');
const vscode = require('vscode');

const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function until(what, probe, timeout = 60000) {
	const deadline = Date.now() + timeout;
	let last;
	while (Date.now() < deadline) {
		last = await probe();
		if (last) return last;
		await wait(250);
	}
	throw new Error(`Timed out waiting for ${what}`);
}

exports.run = async function run() {
	const folder = vscode.workspace.workspaceFolders[0].uri.fsPath;
	const sign = vscode.Uri.file(path.join(folder, 'scripts', 'spinning-sign.csx'));

	const document = await vscode.workspace.openTextDocument(sign);
	const editor = await vscode.window.showTextDocument(document);
	assert.equal(document.languageId, 'sbox-csx', '.csx files open as s&box scripts');

	// Hover on "FromYaw" comes from the engine API through the language server.
	const fromYaw = document.positionAt(document.getText().indexOf('FromYaw') + 2);
	const hovers = await until('hover from the language server', async () => {
		const result = await vscode.commands.executeCommand('vscode.executeHoverProvider', sign, fromYaw);
		return result?.length ? result : undefined;
	});
	const hoverText = hovers.flatMap((hover) => hover.contents).map((content) => content.value ?? content).join('\n');
	console.log('hover:', JSON.stringify(hoverText));
	assert.match(hoverText, /Rotation Rotation\.FromYaw\(float yaw\)/);

	// Completion for an inherited member typed without "this.".
	const insertAt = document.positionAt(document.getText().indexOf('WorldRotation'));
	await editor.edit((edit) => edit.insert(insertAt, 'WorldPos\n        '));
	const caret = insertAt.translate(0, 'WorldPos'.length);
	const completions = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider', sign, caret);
	const labels = completions.items.map((item) => item.label.label ?? item.label);
	console.log('completion:', labels.slice(0, 5).join(', '));
	assert.ok(labels.includes('WorldPosition'), 'WorldPosition is suggested');

	// The half-typed statement is reported by Breen, in the Problems panel.
	const problems = await until('diagnostics', () => {
		const found = vscode.languages.getDiagnostics(sign);
		return found.length ? found : undefined;
	});
	console.log('diagnostics:', problems.map((problem) => `${problem.source} ${problem.code}: ${problem.message}`).join(' | '));
	assert.equal(problems[0].source, 'breen');

	// Outline.
	const symbols = await vscode.commands.executeCommand('vscode.executeDocumentSymbolProvider', sign);
	console.log('outline:', symbols.map((symbol) => `${symbol.name}[${symbol.children.map((child) => child.name).join(',')}]`).join(' '));
	assert.equal(symbols[0].name, 'SpinningSign');

	// Leave the fixture on disk untouched.
	await vscode.commands.executeCommand('workbench.action.files.revert');
	console.log('All in-editor checks passed.');
};
