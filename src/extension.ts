import { execFile } from 'node:child_process';
import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { promisify } from 'node:util';
import * as vscode from 'vscode';
import { LanguageClient, LanguageClientOptions, ServerOptions, State } from 'vscode-languageclient/node';

const run = promisify(execFile);
const languageId = 'sbox-csx';

let client: LanguageClient | undefined;
let output: vscode.OutputChannel;
let status: vscode.LanguageStatusItem;
let restartTimer: NodeJS.Timeout | undefined;
/** Serializes starts and stops so a restart never overlaps the one before it. */
let transition: Promise<void> = Promise.resolve();

export async function activate(context: vscode.ExtensionContext): Promise<void> {
	output = vscode.window.createOutputChannel('s&box csx');
	status = vscode.languages.createLanguageStatusItem('sboxCsx.status', { language: languageId });
	status.name = 's&box csx';
	status.command = { command: 'sboxCsx.restartServer', title: 'Restart' };
	context.subscriptions.push(output, status);

	context.subscriptions.push(
		vscode.commands.registerCommand('sboxCsx.restartServer', () => restart(context)),
		vscode.commands.registerCommand('sboxCsx.selectSboxPath', () => selectSboxPath()),
		vscode.workspace.onDidChangeConfiguration((event) => {
			if (['sboxCsx.sboxPath', 'sboxCsx.dotnetPath', 'sboxCsx.warnUnresolvedNames'].some((key) => event.affectsConfiguration(key))) {
				void restart(context);
			}
		}),
		vscode.workspace.onDidChangeWorkspaceFolders(() => void restart(context)),
	);

	// The server reads the project's compiled C# when it starts. When the s&box editor recompiles
	// the project, start over so scripts see the new types.
	const compiled = vscode.workspace.createFileSystemWatcher('**/.sbox/bin/*.dll');
	const recompiled = () => {
		clearTimeout(restartTimer);
		restartTimer = setTimeout(() => {
			output.appendLine('Compiled project code changed; restarting the language server.');
			void restart(context);
		}, 2000);
	};
	compiled.onDidChange(recompiled);
	compiled.onDidCreate(recompiled);
	context.subscriptions.push(compiled, { dispose: () => clearTimeout(restartTimer) });

	await restart(context);
}

export function deactivate(): Promise<void> {
	return (transition = transition.then(stop));
}

function restart(context: vscode.ExtensionContext): Promise<void> {
	return (transition = transition.then(stop).then(() => start(context)).catch((error) => {
		output.appendLine(`Could not start the language server: ${error?.stack ?? error}`);
	}));
}

async function stop(): Promise<void> {
	const running = client;
	client = undefined;
	if (!running) return;
	try {
		await running.stop(2000);
	} catch {
		// It was already gone, or did not answer in time and was killed.
	}
}

async function start(context: vscode.ExtensionContext): Promise<void> {
	const config = vscode.workspace.getConfiguration('sboxCsx');
	const dotnet = config.get<string>('dotnetPath') || 'dotnet';

	const managed = await findManagedDirectory();
	if (!managed) {
		setStatus(vscode.LanguageStatusSeverity.Warning, 's&box not found', 'Syntax colouring only. Set the s&box install folder to enable diagnostics and completion.');
		const choice = await vscode.window.showWarningMessage(
			's&box csx: could not find an s&box install, so only syntax colouring is available. Select the s&box folder to enable diagnostics and completion.',
			'Select Folder',
		);
		if (choice) await selectSboxPath();
		return;
	}

	const runtimeProblem = await checkRuntime(dotnet);
	if (runtimeProblem) {
		setStatus(vscode.LanguageStatusSeverity.Error, '.NET 11 not found', runtimeProblem);
		void vscode.window.showErrorMessage(`s&box csx: ${runtimeProblem}`, 'Get .NET').then((choice) => {
			if (choice) void vscode.env.openExternal(vscode.Uri.parse('https://dotnet.microsoft.com/download/dotnet/10.0'));
		});
		return;
	}

	const serverDll = context.asAbsolutePath(path.join('server-bin', 'SboxCsx.LanguageServer.dll'));
	if (!fs.existsSync(serverDll)) {
		setStatus(vscode.LanguageStatusSeverity.Error, 'Server not built', `Missing ${serverDll}. Run "npm run build".`);
		void vscode.window.showErrorMessage(`s&box csx: the language server has not been built (${serverDll}). Run "npm run build" in the extension folder.`);
		return;
	}

	const serverOptions: ServerOptions = { command: dotnet, args: [serverDll, '--managed', managed] };
	const clientOptions: LanguageClientOptions = {
		documentSelector: [{ language: languageId }],
		outputChannel: output,
		initializationOptions: { warnUnresolvedNames: config.get<boolean>('warnUnresolvedNames', true) },
		synchronize: { fileEvents: vscode.workspace.createFileSystemWatcher('**/*.csx') },
	};

	output.appendLine(`Starting the language server with the engine at ${managed}`);
	const starting = new LanguageClient('sboxCsx', 's&box csx', serverOptions, clientOptions);
	starting.onDidChangeState((event) => {
		if (client !== starting) return;
		if (event.newState === State.Running) setStatus(vscode.LanguageStatusSeverity.Information, 's&box csx', `Engine: ${managed}`);
		else if (event.newState === State.Stopped) setStatus(vscode.LanguageStatusSeverity.Warning, 's&box csx stopped', 'The language server is not running.');
	});
	client = starting;
	setStatus(vscode.LanguageStatusSeverity.Information, 's&box csx starting…', `Engine: ${managed}`);
	await starting.start();

	// The server reads compiled game code once. It says when that code was rebuilt, wherever it lives.
	starting.onNotification('sboxCsx/assembliesChanged', (params: { path: string }) => {
		if (client !== starting) return;
		output.appendLine(`${params.path} changed; restarting the language server.`);
		void restart(context);
	});
}

function setStatus(severity: vscode.LanguageStatusSeverity, text: string, detail: string): void {
	status.severity = severity;
	status.text = text;
	status.detail = detail;
}

async function selectSboxPath(): Promise<void> {
	const picked = await vscode.window.showOpenDialog({
		canSelectFolders: true,
		canSelectFiles: false,
		canSelectMany: false,
		title: 'Select the s&box install folder (the one containing sbox.exe)',
		openLabel: 'Use This s&box Install',
	});
	if (!picked?.length) return;

	const folder = picked[0].fsPath;
	if (!managedDirectoryOf(folder)) {
		void vscode.window.showErrorMessage(`s&box csx: ${folder} does not look like an s&box install (bin/managed/Breen.dll was not found). Script files need a recent s&box version.`);
		return;
	}
	// Changing the setting restarts the server.
	await vscode.workspace.getConfiguration('sboxCsx').update('sboxPath', folder, vscode.ConfigurationTarget.Global);
}

/** Accepts the install root, its bin folder or the managed folder itself. */
function managedDirectoryOf(folder: string): string | undefined {
	for (const candidate of [folder, path.join(folder, 'managed'), path.join(folder, 'bin', 'managed'), path.join(folder, 'game', 'bin', 'managed')]) {
		if (fs.existsSync(path.join(candidate, 'Breen.dll')) && fs.existsSync(path.join(candidate, 'Sandbox.Engine.dll'))) return candidate;
	}
	return undefined;
}

async function findManagedDirectory(): Promise<string | undefined> {
	const configured = vscode.workspace.getConfiguration('sboxCsx').get<string>('sboxPath')?.trim();
	if (configured) {
		const managed = managedDirectoryOf(configured);
		if (managed) return managed;
		output.appendLine(`sboxCsx.sboxPath is set to ${configured}, but bin/managed/Breen.dll was not found there. Trying to detect s&box instead.`);
	}

	// The s&box launcher records the install it last ran from.
	const lastUsed = await lastUsedEngine();
	if (lastUsed) {
		const managed = managedDirectoryOf(lastUsed);
		if (managed) return managed;
		output.appendLine(`FACEPUNCH_ENGINE points at ${lastUsed}, but bin/managed/Breen.dll was not found there.`);
	}

	// The project files s&box generates reference the install the project was last opened with.
	try {
		const projects = await vscode.workspace.findFiles('**/*.csproj', '**/{node_modules,obj,bin}/**', 50);
		for (const project of projects) {
			const text = await fs.promises.readFile(project.fsPath, 'utf8');
			const reference = /Include="([^"]*?)[\\/]Sandbox\.Engine\.dll"/i.exec(text);
			if (!reference) continue;
			const managed = managedDirectoryOf(path.resolve(path.dirname(project.fsPath), reference[1]));
			if (managed) return managed;
		}
	} catch (error) {
		output.appendLine(`Could not read project files while looking for s&box: ${error}`);
	}

	for (const library of await steamLibraries()) {
		const managed = managedDirectoryOf(path.join(library, 'steamapps', 'common', 'sbox'));
		if (managed) return managed;
	}
	return undefined;
}

/**
 * The launcher writes FACEPUNCH_ENGINE to the user's environment each time it starts. On Windows the
 * registry holds the current value; this process only has the one from when VS Code was started.
 */
async function lastUsedEngine(): Promise<string | undefined> {
	if (process.platform === 'win32') {
		try {
			const { stdout } = await run('reg', ['query', 'HKCU\\Environment', '/v', 'FACEPUNCH_ENGINE'], { windowsHide: true });
			const match = /FACEPUNCH_ENGINE\s+REG(?:_EXPAND)?_SZ\s+(.+)/i.exec(stdout);
			if (match?.[1].trim()) return match[1].trim();
		} catch {
			// Not set for this user.
		}
	}
	return process.env.FACEPUNCH_ENGINE?.trim() || undefined;
}

async function steamLibraries(): Promise<string[]> {
	const roots: string[] = [];
	if (process.platform === 'win32') {
		for (const key of ['HKCU\\Software\\Valve\\Steam', 'HKLM\\SOFTWARE\\WOW6432Node\\Valve\\Steam']) {
			try {
				const { stdout } = await run('reg', ['query', key], { windowsHide: true });
				const match = /(?:SteamPath|InstallPath)\s+REG_SZ\s+(.+)/i.exec(stdout);
				if (match) roots.push(match[1].trim());
			} catch {
				// Key not present.
			}
		}
		roots.push('C:\\Program Files (x86)\\Steam');
	} else {
		roots.push(path.join(os.homedir(), '.steam', 'steam'), path.join(os.homedir(), '.local', 'share', 'Steam'));
	}

	const libraries = new Set<string>();
	for (const root of roots) {
		libraries.add(path.normalize(root));
		try {
			const manifest = await fs.promises.readFile(path.join(root, 'steamapps', 'libraryfolders.vdf'), 'utf8');
			for (const match of manifest.matchAll(/"path"\s+"([^"]+)"/g)) {
				libraries.add(path.normalize(match[1].replace(/\\\\/g, '\\')));
			}
		} catch {
			// No Steam here.
		}
	}
	return [...libraries];
}

/** Returns a message when the configured dotnet cannot run the server, or undefined when it can. */
async function checkRuntime(dotnet: string): Promise<string | undefined> {
	try {
		const { stdout } = await run(dotnet, ['--list-runtimes'], { windowsHide: true });
		const majors = [...stdout.matchAll(/^Microsoft\.NETCore\.App (\d+)\./gm)].map((match) => Number(match[1]));
		if (majors.some((major) => major >= 11)) return undefined;
		return `The language server needs the .NET 11 runtime, but "${dotnet}" only has ${majors.length ? `.NET ${[...new Set(majors)].join(', ')}` : 'no runtimes'} installed.`;
	} catch {
		return `Could not run "${dotnet}". Install the .NET 11 runtime, or set sboxCsx.dotnetPath.`;
	}
}
