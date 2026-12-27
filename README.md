# s&box Scripts (csx) for VS Code

Language support for s&box `.csx` script files, the C#-like scripting language compiled by
[Breen](https://www.nuget.org/packages/Facepunch.Breen).

The extension does not reimplement the language. Its language server loads Breen and the engine's
own type catalog from your s&box install, so errors and suggestions are the ones the game itself
would produce, restricted to the API that scripts are actually allowed to use.

## Features

- **Diagnostics** from Breen as you type, for every script in the workspace, with Breen's own codes
  (`SCR_BIND`, `SCR_TYPE`, …) and C# syntax errors.
- **Completion** for engine types and members, your project's C# types, and declarations in other
  script files, with the engine's documentation.
- **Hover**, **parameter help**, **go to definition** (within and across script files) and the
  **outline**.
- Scripts see each other: a class or function declared in one `.csx` resolves in the others, including
  unsaved edits.
- A warning for names nothing defines. Breen reads an unknown name as an external input, which a
  script file never receives, so it would only fail once the file runs.
- Syntax colouring (the C# grammar) and snippets: `component`, `prop`, `onstart`, `onupdate`,
  `onfixedupdate`, `global`, `local`, `asyncfn`, `log`.

## Requirements

- **An s&box build with script file support.** The extension reads `bin/managed/Breen.dll` from the
  install. Builds from before script files existed ship an older Breen; with those you get colouring
  and a message saying so.
- **The .NET 11 runtime**, to run the language server (`dotnet --list-runtimes` should list
  `Microsoft.NETCore.App 11.x`).

## Installing

1. Download `sbox-csx-<version>-sbox-<s&box version>.vsix` from the
   [latest release](https://github.com/MrBrax/vscode-csx/releases/latest). Each release names the s&box
   version it was built and tested for, such as `sbox-csx-0.1.1-sbox-26.12.18.vsix`.
2. In VS Code, open the Extensions view, choose **…** › **Install from VSIX...** and pick the file.
   Or from a terminal: `code --install-extension sbox-csx-0.1.1-sbox-26.12.18.vsix`.

VS Code does not update extensions installed this way. After an s&box update, check for a release
built for it and install it the same way.

## Finding s&box

In order:

1. The `sboxCsx.sboxPath` setting (the folder containing `sbox.exe`), if set.
2. The `FACEPUNCH_ENGINE` environment variable, which the s&box launcher sets to the install it
   last ran from.
3. The install referenced by the project's generated `.csproj` files.
4. The `sbox` app in your Steam libraries.

Use **s&box csx: Select s&box Install Folder** to set it from a folder picker. The language status
item (the `{}` in the status bar while a `.csx` file is focused) shows which engine is in use.

## Your project's C# types

Scripts can use and derive from compiled game code. The server loads it from disk when it starts:

- the base addon and package dependencies, from the `.sbox/bin` folders the editor caches them in;
- for an addon, its parent package: from `.sbox/bin` when the addon has a `Code` folder, otherwise from
  the newest copy s&box has downloaded. Open the addon in the editor once to download it, and restart the
  language server to pick up a newer version. A parent that only exists as a local project is not in the
  download cache; the **s&box csx** output channel says when a parent's code was not found;
- your project's own code, from the output of its generated `.csproj`. That file only exists after
  the project has been built outside the editor (`dotnet build`, or a build in your IDE). If it is
  missing, the **s&box csx** output channel says which file it was looking for.

When any of those assemblies is rebuilt, the server restarts to pick up the changes.

## Settings

| Setting | Default | |
| --- | --- | --- |
| `sboxCsx.sboxPath` | *(detect)* | s&box install folder. |
| `sboxCsx.dotnetPath` | `dotnet` | The `dotnet` executable that runs the server. |
| `sboxCsx.warnUnresolvedNames` | `true` | Warn about undefined names. Turn off if your `.csx` files are run from code with inputs (`CreateScript(...).With(...)`). |
| `sboxCsx.trace.server` | `off` | Log the protocol traffic. |

## Things to know

- **`.csx` and the C# extension.** The C# extension also claims `.csx` (for `dotnet-script`). This
  extension sets `files.associations` so `.csx` opens as an s&box script by default. To get the old
  behaviour back in a workspace, set `"files.associations": { "*.csx": "csharp" }`.
- **One error at a time.** Breen stops at the first compile error in a file, so fixing one can reveal
  the next.
- **Members without `this.`** Breen compiles `WorldPosition` inside a component, but its editor
  queries do not resolve members used without `this.`. The server works around that for completion,
  hover and parameter help. Diagnostics are never affected by the workaround.
- **One environment per window.** All scripts in the workspace share one set of declarations, as
  they do in a running game. Opening several unrelated projects in one window mixes them.
- Startup code in scripts is never executed by the extension.

## Building from source

```sh
npm install
npm run build          # publishes the server to server-bin/ and bundles the client to dist/
```

Press <kbd>F5</kbd> to launch a development host on `test-fixtures/`. To build an installable
package: `npx vsce package`, then `code --install-extension sbox-csx-<version>.vsix`.

### Tests

```sh
# Language server, driven over stdio:
node test/lsp-smoke.mjs "<s&box>/bin/managed"

# The extension inside an isolated VS Code instance:
node test/vscode/run.mjs "<path to Code executable>" "<s&box install folder>"
```

Instead of an install, the tests can use an engine built from [sbox-public](https://github.com/Facepunch/sbox-public).
Only the managed assemblies the server loads are needed, which takes about a minute:

```sh
pwsh scripts/build-engine.ps1 -Source ../sbox-public
node test/lsp-smoke.mjs ../sbox-public/game/bin/managed
```

CI does this on every push and once a day, against two versions of sbox-public:

- **The latest release tag** (such as `26.12.18`), which is what Steam ships. The extension is built
  against that tag's Breen and Roslyn, and a failure here blocks releases.
- **`master`**, as an early warning: the extension as built for the release, run against the upcoming
  engine, and compiled against its Breen and Roslyn when they change. A failure here blocks nothing.

When a daily run fails it opens, or comments on, an issue labelled `engine-break` (the release) or
`engine-upcoming` (master). The Breen and Roslyn versions in `server/SboxCsx.LanguageServer.csproj`
are only defaults for local builds; CI warns when they fall behind the release.

### Releasing

Bump `version` in `package.json`, commit, then push a matching tag (`git tag v0.2.0 && git push --tags`).
The release workflow runs CI, attaches the `.vsix` that CI built and tested to a GitHub release, and
publishes to the VS Code Marketplace and Open VSX when the `VSCE_PAT` and `OVSX_PAT` repository secrets are set.

The server also has a command-line probe that analyzes a file or folder and prints what Breen
reports. `/*?*/` in a file marks a caret to query for completions, symbol and signature:

```sh
dotnet server-bin/SboxCsx.LanguageServer.dll --managed "<s&box>/bin/managed" --probe path/to/scripts
```

Add `--assembly path/to/Game.dll` (repeatable) to load compiled game code, as the server does for a project.

## How it works

`server/` is a .NET language server. It compiles against the `Facepunch.Breen` package but ships
neither Breen nor Roslyn: at run time both are loaded from the s&box install, along with the engine
assemblies. It then builds the same pieces a running game uses, without starting the engine:

- the engine's `TypeLibrary`, filled the way `Game.InitTypeLibrary` fills it, which decides which
  types and members are exposed;
- the engine's script resolver on top of it, handed to a Breen `ScriptSystem` configured like the
  engine's;
- a Breen `ScriptModule` holding every script file's declarations. Files are published without
  running their startup code, and each file is analyzed in that shared environment.

The `TypeLibrary` and resolver are internal to the engine and reached by reflection, so a future
engine change can break this. When that happens the server reports it and colouring keeps working.
