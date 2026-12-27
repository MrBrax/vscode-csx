using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Breen;

namespace SboxCsx;

/// <summary>
/// Language server for s&amp;box script files. All work happens on one thread because Breen is thread-affine;
/// a second thread only reads the protocol stream.
/// </summary>
internal sealed partial class LanguageServer
{
	private const int DebounceMilliseconds = 300;
	// Above this many scripts, only open files are checked after each change.
	private const int WorkspaceDiagnosticsLimit = 300;

	private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	private static readonly HashSet<string> SkippedFolders = new( StringComparer.OrdinalIgnoreCase ) { "node_modules", "obj", "bin" };

	private readonly string _managed;
	private readonly JsonRpc _rpc;
	private readonly BlockingCollection<JsonObject?> _queue = new();
	private readonly Dictionary<string, Document> _documents = new( PathComparer );
	private readonly List<string> _folders = [];
	private EngineHost? _host;
	private bool _warnUnresolved = true;
	private bool _shutdown;
	private long _dirtySince = -1;
	private readonly Dictionary<string, DateTime> _assemblyStamps = new( PathComparer );
	private long _assembliesChecked;
	private bool _assembliesChanged;

	private sealed class Document( string path, string uri, string text )
	{
		public string Path { get; } = path;
		public string Uri { get; set; } = uri;
		public bool IsOpen { get; set; }
		public string Text { get; private set; } = text;
		public LineIndex Lines { get; private set; } = new( text );
		public EditorAnalysis? Analysis { get; private set; }
		public Shadow? Shadow { get; private set; }
		private Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax? _root;
		private List<Declaration>? _declarations;

		public Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax Root => _root ??= SboxCsx.Declarations.ParseTree( Text );
		public List<Declaration> Declarations => _declarations ??= SboxCsx.Declarations.Parse( Root );

		/// <summary>Short type names the last analysis found ambiguous, with the engine's message.</summary>
		public Dictionary<string, string> Ambiguities { get; private set; } = [];

		public EditorAnalysis Analyze( EngineHost host )
		{
			if ( Analysis is null ) (Analysis, Ambiguities) = host.AnalyzeWithAmbiguities( Text, Path );
			return Analysis;
		}

		/// <summary>The analysis used for editor queries; see <see cref="SboxCsx.Shadow"/>.</summary>
		public Shadow Queries( EngineHost host ) => Shadow ??= SboxCsx.Shadow.Create( Text, Analyze( host ), Root, source => host.Analyze( source, Path ) );

		/// <summary>Other files' declarations changed, so this file's meaning may have too.</summary>
		public void InvalidateAnalysis()
		{
			Analysis = null;
			Shadow = null;
		}
		public string? PublishedUri { get; set; }
		public string? PublishedDiagnostics { get; set; }

		public void SetText( string value )
		{
			if ( value == Text ) return;
			Text = value;
			Lines = new LineIndex( value );
			InvalidateAnalysis();
			_root = null;
			_declarations = null;
		}
	}

	public LanguageServer( string managed, Stream input, Stream output )
	{
		_managed = managed;
		_rpc = new JsonRpc( input, output );
	}

	public int Run()
	{
		var reader = new Thread( () =>
		{
			try
			{
				while ( _rpc.Read() is { } message ) _queue.Add( message );
			}
			catch ( Exception )
			{
				// A broken stream ends the session the same way a closed one does.
			}
			_queue.Add( null );
		} ) { IsBackground = true, Name = "protocol reader" };
		reader.Start();

		while ( true )
		{
			var wait = Timeout.Infinite;
			if ( _dirtySince >= 0 )
			{
				wait = (int)Math.Max( 0, DebounceMilliseconds - (Environment.TickCount64 - _dirtySince) );
			}

			if ( _queue.TryTake( out var message, wait ) )
			{
				if ( message is null ) return _shutdown ? 0 : 1;
				if ( !Handle( message ) ) return _shutdown ? 0 : 1;
				CheckAssemblies();
			}
			else
			{
				Guard( Refresh );
			}
		}
	}

	private void Guard( Action action )
	{
		try
		{
			action();
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			Log( $"Error: {e}" );
		}
	}

	/// <summary>
	/// Compiled game code is read once, at startup. When it is rebuilt, ask the client to start a fresh server,
	/// since loaded assemblies cannot be replaced in place.
	/// </summary>
	private void CheckAssemblies()
	{
		if ( _assembliesChanged || Environment.TickCount64 - _assembliesChecked < 5000 ) return;
		_assembliesChecked = Environment.TickCount64;
		foreach ( var (path, stamp) in _assemblyStamps )
		{
			try
			{
				if ( File.GetLastWriteTimeUtc( path ) == stamp ) continue;
			}
			catch ( Exception )
			{
				continue;
			}
			_assembliesChanged = true;
			_rpc.Notify( "sboxCsx/assembliesChanged", new JsonObject { ["path"] = path } );
			return;
		}
	}

	private void Log( string message, int type = 3 ) => _rpc.Notify( "window/logMessage", new JsonObject { ["type"] = type, ["message"] = message } );

	/// <summary>Returns false when the client asked the process to exit.</summary>
	private bool Handle( JsonObject message )
	{
		var method = message["method"]?.GetValue<string>();
		var id = message["id"];
		var parameters = message["params"];
		if ( method is null ) return true; // A response to one of our requests; we never wait on any.

		try
		{
			switch ( method )
			{
				case "initialize":
					_rpc.Respond( id, Initialize( parameters ) );
					break;
				case "initialized":
					StartHost();
					break;
				case "shutdown":
					_shutdown = true;
					_rpc.Respond( id, null );
					break;
				case "exit":
					return false;
				case "textDocument/didOpen":
					DidOpen( parameters?["textDocument"] );
					break;
				case "textDocument/didChange":
					DidChange( parameters );
					break;
				case "textDocument/didClose":
					DidClose( parameters?["textDocument"]?["uri"]?.GetValue<string>() );
					break;
				case "workspace/didChangeWatchedFiles":
					DidChangeWatchedFiles( parameters?["changes"] as JsonArray );
					break;
				case "textDocument/completion":
					_rpc.Respond( id, Completion( parameters ) );
					break;
				case "textDocument/hover":
					_rpc.Respond( id, Hover( parameters ) );
					break;
				case "textDocument/signatureHelp":
					_rpc.Respond( id, SignatureHelp( parameters ) );
					break;
				case "textDocument/definition":
					_rpc.Respond( id, Definition( parameters ) );
					break;
				case "textDocument/documentSymbol":
					_rpc.Respond( id, DocumentSymbols( parameters ) );
					break;
				default:
					if ( id is not null ) _rpc.RespondError( id, -32601, $"Unsupported method: {method}" );
					break;
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			Log( $"{method} failed: {e}", 1 );
			if ( id is not null ) _rpc.RespondError( id, -32603, e.Message );
		}

		return true;
	}

	private JsonObject Initialize( JsonNode? parameters )
	{
		if ( parameters?["workspaceFolders"] is JsonArray folders )
		{
			foreach ( var folder in folders )
			{
				if ( folder?["uri"]?.GetValue<string>() is { } uri && PathFromUri( uri ) is { } path ) _folders.Add( path );
			}
		}
		else if ( parameters?["rootUri"]?.GetValue<string>() is { } rootUri && PathFromUri( rootUri ) is { } root )
		{
			_folders.Add( root );
		}

		if ( parameters?["initializationOptions"]?["warnUnresolvedNames"] is JsonValue warn && warn.TryGetValue<bool>( out var enabled ) )
		{
			_warnUnresolved = enabled;
		}

		return new JsonObject
		{
			["capabilities"] = new JsonObject
			{
				["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1 },
				["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray( "." ) },
				["hoverProvider"] = true,
				["signatureHelpProvider"] = new JsonObject
				{
					["triggerCharacters"] = new JsonArray( "(", "," ),
					["retriggerCharacters"] = new JsonArray( ")" )
				},
				["definitionProvider"] = true,
				["documentSymbolProvider"] = true
			},
			["serverInfo"] = new JsonObject { ["name"] = "s&box csx language server" }
		};
	}

	private void StartHost()
	{
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var assemblies = FindProjectAssemblies();
		foreach ( var path in assemblies )
		{
			try { _assemblyStamps[path] = File.GetLastWriteTimeUtc( path ); } catch ( Exception ) { }
		}
		// An install from before script files existed has a Breen without the APIs this server is built on.
		if ( EngineHost.FindIncompatibility() is { } incompatibility )
		{
			Log( $"{incompatibility} Engine: {_managed}", 1 );
			_rpc.Notify( "window/showMessage", new JsonObject
			{
				["type"] = 2,
				["message"] = $"s&box csx: {incompatibility} Only syntax colouring is available. Point the sboxCsx.sboxPath setting at a newer s&box build to enable diagnostics and completion."
			} );
			return;
		}

		try
		{
			_host = CreateHost( assemblies );
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			Log( $"Could not start the script environment from {_managed}: {e}", 1 );
			_rpc.Notify( "window/showMessage", new JsonObject
			{
				["type"] = 1,
				["message"] = e is TypeLoadException or MissingMemberException
					? $"s&box csx: this s&box install's script compiler differs from the one this extension was built for ({e.Message}). Updating the extension or s&box should fix it."
					: $"s&box csx: could not load the script environment from this s&box install ({e.GetBaseException().Message}). See the output channel for details."
			} );
			return;
		}

		Log( $"Script environment ready in {watch.ElapsedMilliseconds} ms (Breen {_host.BreenVersion}, engine at {_managed})." );
		foreach ( var ident in _missingParents )
		{
			Log( $"The compiled code of the parent package {ident} was not found, so its types are unknown. Open the addon in the s&box editor once to download it, then restart the language server. If the parent is a local project, open or build it, or give the addon a Code folder so the editor writes the parent's code to .sbox/bin.", 2 );
		}
		Log( assemblies.Count == 0
			? "No compiled game code was found. Types from the base addon and the project's C# code will be unknown."
			: $"Compiled game code: {string.Join( ", ", assemblies )}" );
		if ( !_projectCodeFound && _projectCodeExpected.Count > 0 )
		{
			Log( $"The project's own C# types are not available because it has not been built: {string.Join( ", ", _projectCodeExpected )}. Build the project (for example with 'dotnet build') and they will appear.", 2 );
		}
		foreach ( var warning in _host.Warnings ) Log( warning, 2 );

		foreach ( var folder in _folders )
		{
			foreach ( var path in FindFiles( folder, "*.csx", 12 ) )
			{
				var full = Path.GetFullPath( path );
				if ( _documents.ContainsKey( full ) ) continue;
				if ( ReadFile( full ) is { } text ) _documents[full] = new Document( full, UriFromPath( full ), text );
			}
		}

		Log( $"Found {_documents.Count} script file(s) in the workspace." );
		Refresh();
	}

	// Kept out of line so a mismatched Breen fails here, where it is caught, and not while compiling the caller.
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	private EngineHost CreateHost( List<string> assemblies ) => new( _managed, assemblies );

	/// <summary>
	/// Compiled game code that scripts can use and derive from: the base addon and package dependencies
	/// that the editor caches in .sbox/bin folders, and the project's own code when it has been built.
	/// </summary>
	private List<string> FindProjectAssemblies()
	{
		var result = FindCachedAssemblies();

		// The project's own code is only on disk if it was built from its generated project file.
		var replacedBase = false;
		foreach ( var folder in _folders )
		{
			foreach ( var project in FindFiles( folder, "*.csproj", 5 ) )
			{
				if ( ReadFile( project ) is not { } text || text.Contains( "Sandbox.Tools.dll", StringComparison.OrdinalIgnoreCase ) ) continue;
				var name = AssemblyNameElement().Match( text ) is { Success: true } named ? named.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension( project );
				if ( name.Contains( "editor", StringComparison.OrdinalIgnoreCase ) || name.Contains( "unittest", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( OutputPathElement().Match( text ) is not { Success: true } output ) continue;

				string directory;
				try
				{
					directory = Path.GetFullPath( Path.Combine( Path.GetDirectoryName( project )!, WebUtility.HtmlDecode( output.Groups[1].Value.Trim() ) ) );
				}
				catch ( Exception )
				{
					continue;
				}

				var built = Path.Combine( directory, name + ".dll" );
				if ( !File.Exists( built ) )
				{
					_projectCodeExpected.Add( built );
					continue;
				}

				_projectCodeFound = true;
				AssemblyResolver.RegisterFallbackFolder( directory );
				if ( !result.Contains( built, PathComparer ) ) result.Add( built );

				// That build refers to the base addon by its project name. Use the same copy for the catalog
				// so the project's types and the base types they derive from agree.
				var baseLibrary = Path.Combine( directory, "Base Library.dll" );
				if ( !replacedBase && File.Exists( baseLibrary ) )
				{
					replacedBase = true;
					result.RemoveAll( path => Path.GetFileName( path ).Equals( "package.base.dll", StringComparison.OrdinalIgnoreCase ) );
					result.Insert( 0, baseLibrary );
				}
			}
		}
		return result;
	}

	private readonly List<string> _projectCodeExpected = [];
	private bool _projectCodeFound;

	[GeneratedRegex( @"<AssemblyName>([^<]+)</AssemblyName>", RegexOptions.IgnoreCase )]
	private static partial Regex AssemblyNameElement();

	[GeneratedRegex( @"<OutputPath>([^<]+)</OutputPath>", RegexOptions.IgnoreCase )]
	private static partial Regex OutputPathElement();

	private readonly List<string> _missingParents = [];

	private static readonly EnumerationOptions AnyCase = new() { MatchCasing = MatchCasing.CaseInsensitive };

	/// <summary>
	/// The package an addon extends, as "org.name", or null. The editor loads it for these project types only.
	/// </summary>
	private static string? ParentPackage( string project )
	{
		if ( ReadFile( project ) is not { } text ) return null;
		try
		{
			var config = JsonNode.Parse( text, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
				new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
			if ( config?["Type"]?.GetValue<string>()?.ToLowerInvariant() is not ("addon" or "mount") ) return null;
			// A version can follow the name: org.name#1234.
			var ident = config["Metadata"]?["ParentPackage"]?.GetValue<string>()?.Split( '#' )[0].Trim();
			return ident?.Split( '.' ) is [{ Length: > 0 }, { Length: > 0 }] ? ident : null;
		}
		catch ( Exception e ) when ( e is JsonException or InvalidOperationException )
		{
			return null;
		}
	}

	/// <summary>
	/// The newest compiled code of a published package in the engine's download cache. The engine stores it as
	/// download/assets/[_bin/]package_org_name.[crc].dll (AssetDownloadCache.CreateCacheFilename).
	/// </summary>
	private string? FindDownloadedPackage( string ident )
	{
		var assembly = $"package.{ident}";
		var pattern = $"{NotAlphanumeric().Replace( assembly, "_" )}.*.dll";
		var cache = Path.GetFullPath( Path.Combine( _managed, "..", "..", "download", "assets" ) );
		try
		{
			return new[] { Path.Combine( cache, "_bin" ), cache }
				.Where( Directory.Exists )
				.SelectMany( folder => Directory.EnumerateFiles( folder, pattern, AnyCase ) )
				.OrderByDescending( File.GetLastWriteTimeUtc )
				.FirstOrDefault( path => assembly.Equals( AssemblyNameOf( path ), StringComparison.OrdinalIgnoreCase ) );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>The name inside an assembly file, or null when it is not a readable assembly.</summary>
	private static string? AssemblyNameOf( string path )
	{
		try
		{
			return System.Reflection.AssemblyName.GetAssemblyName( path ).Name;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or BadImageFormatException )
		{
			return null;
		}
	}

	[GeneratedRegex( "[^a-zA-Z0-9]" )]
	private static partial Regex NotAlphanumeric();

	private List<string> FindCachedAssemblies()
	{
		var folders = new List<string>();
		var projects = new List<string>();
		var baseAddon = Path.GetFullPath( Path.Combine( _managed, "..", "..", "addons", "base", ".sbox", "bin" ) );
		if ( Directory.Exists( baseAddon ) ) folders.Add( baseAddon );

		foreach ( var folder in _folders )
		{
			// The workspace may be a folder inside the project, such as Assets.
			for ( var parent = new DirectoryInfo( folder ); parent is not null; parent = parent.Parent )
			{
				var bin = Path.Combine( parent.FullName, ".sbox", "bin" );
				var enclosing = FindFiles( parent.FullName, "*.sbproj", 0 ).ToArray();
				if ( Directory.Exists( bin ) ) folders.Add( bin );
				projects.AddRange( enclosing );
				if ( enclosing.Length > 0 || Directory.Exists( bin ) ) break;
			}

			// Or it may contain several projects and their libraries.
			foreach ( var project in FindFiles( folder, "*.sbproj", 5 ) )
			{
				projects.Add( project );
				var bin = Path.Combine( Path.GetDirectoryName( project )!, ".sbox", "bin" );
				if ( Directory.Exists( bin ) ) folders.Add( bin );
			}
		}

		var result = new List<string>();
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var folder in folders.Distinct( PathComparer ) )
		{
			foreach ( var path in Directory.GetFiles( folder, "*.dll" ) )
			{
				var name = Path.GetFileNameWithoutExtension( path );
				// Editor assemblies are not part of the game's script environment.
				if ( name.EndsWith( ".editor", StringComparison.OrdinalIgnoreCase ) || name.Contains( ".editor.", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( names.Add( name ) ) result.Add( path );
			}
		}

		// The editor only writes the parent package's code to .sbox/bin for an addon with a Code folder.
		// Script-only addons get it from where the engine downloaded it.
		foreach ( var ident in projects.Distinct( PathComparer ).Select( ParentPackage ).OfType<string>().Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			if ( !names.Add( $"package.{ident}" ) ) continue;
			if ( FindDownloadedPackage( ident ) is { } downloaded ) result.Add( downloaded );
			else _missingParents.Add( ident );
		}
		return result;
	}

	private static IEnumerable<string> FindFiles( string folder, string pattern, int depth )
	{
		string[] files = [];
		string[] children = [];
		try
		{
			files = Directory.GetFiles( folder, pattern );
			if ( depth > 0 ) children = Directory.GetDirectories( folder );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
		}

		foreach ( var file in files ) yield return file;
		foreach ( var child in children )
		{
			var name = Path.GetFileName( child );
			if ( name.StartsWith( '.' ) || SkippedFolders.Contains( name ) ) continue;
			foreach ( var file in FindFiles( child, pattern, depth - 1 ) ) yield return file;
		}
	}

	private static string? ReadFile( string path )
	{
		try
		{
			return File.ReadAllText( path );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	private static string? PathFromUri( string uri )
	{
		if ( !System.Uri.TryCreate( uri, UriKind.Absolute, out var parsed ) || !parsed.IsFile ) return null;
		var path = System.Uri.UnescapeDataString( parsed.AbsolutePath );
		if ( !string.IsNullOrEmpty( parsed.Host ) ) path = $"//{parsed.Host}{path}";
		else if ( path.Length >= 3 && path[0] == '/' && path[2] == ':' ) path = path[1..];
		try
		{
			return Path.GetFullPath( path );
		}
		catch ( Exception )
		{
			return null;
		}
	}

	private static string UriFromPath( string path ) => new Uri( path ).AbsoluteUri;

	/// <summary>Documents that are not files on disk (such as untitled ones) are keyed by their URI.</summary>
	private static string KeyFromUri( string uri ) => PathFromUri( uri ) ?? uri;

	private Document? Find( JsonNode? parameters ) =>
		parameters?["textDocument"]?["uri"]?.GetValue<string>() is { } uri && _documents.TryGetValue( KeyFromUri( uri ), out var document ) ? document : null;

	private void MarkDirty() => _dirtySince = Environment.TickCount64;

	private void DidOpen( JsonNode? textDocument )
	{
		var uri = textDocument?["uri"]?.GetValue<string>();
		var text = textDocument?["text"]?.GetValue<string>();
		if ( uri is null || text is null ) return;

		var key = KeyFromUri( uri );
		if ( !_documents.TryGetValue( key, out var document ) )
		{
			_documents[key] = document = new Document( key, uri, text );
		}
		document.Uri = uri;
		document.IsOpen = true;
		document.SetText( text );
		MarkDirty();
	}

	private void DidChange( JsonNode? parameters )
	{
		if ( Find( parameters ) is not { } document || parameters?["contentChanges"] is not JsonArray changes || changes.Count == 0 ) return;
		// Full document sync: the last change carries the whole text.
		if ( changes[^1]?["text"]?.GetValue<string>() is { } text )
		{
			document.SetText( text );
			MarkDirty();
		}
	}

	private void DidClose( string? uri )
	{
		if ( uri is null || !_documents.TryGetValue( KeyFromUri( uri ), out var document ) ) return;
		document.IsOpen = false;

		// The file on disk is the truth again, if there is one.
		if ( File.Exists( document.Path ) && ReadFile( document.Path ) is { } text )
		{
			document.SetText( text );
			document.Uri = UriFromPath( document.Path );
		}
		else
		{
			Forget( document );
		}
		MarkDirty();
	}

	private void DidChangeWatchedFiles( JsonArray? changes )
	{
		if ( changes is null ) return;
		foreach ( var change in changes )
		{
			if ( change?["uri"]?.GetValue<string>() is not { } uri || PathFromUri( uri ) is not { } path ) continue;
			if ( !path.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase ) ) continue;

			_documents.TryGetValue( path, out var document );
			if ( document is { IsOpen: true } ) continue; // The editor's text wins while the file is open.

			var deleted = change["type"]?.GetValue<int>() == 3;
			if ( deleted || ReadFile( path ) is not { } text )
			{
				if ( document is not null && (deleted || !File.Exists( path )) ) Forget( document );
			}
			else if ( document is null )
			{
				_documents[path] = new Document( path, UriFromPath( path ), text );
			}
			else
			{
				document.SetText( text );
			}
			MarkDirty();
		}
	}

	private void Forget( Document document )
	{
		_documents.Remove( document.Path );
		if ( document.PublishedUri is not null && document.PublishedDiagnostics is not (null or "[]") )
		{
			_rpc.Notify( "textDocument/publishDiagnostics", new JsonObject { ["uri"] = document.PublishedUri, ["diagnostics"] = new JsonArray() } );
		}
	}

	/// <summary>Publishes changed declarations for other files to use, then reports diagnostics.</summary>
	private void Refresh()
	{
		_dirtySince = -1;
		if ( _host is null ) return;

		var changed = _host.Sync( _documents.Values.ToDictionary( document => document.Path, document => document.Text, StringComparer.Ordinal ) );
		if ( changed )
		{
			// Every file's meaning can depend on any other file's declarations.
			foreach ( var document in _documents.Values ) document.InvalidateAnalysis();
		}

		var everything = _documents.Count <= WorkspaceDiagnosticsLimit;
		foreach ( var document in _documents.Values.ToArray() )
		{
			if ( everything || document.IsOpen ) PublishDiagnostics( document );
		}
	}

	/// <summary>Where a name is used on its own, not as the last part of a qualified name or member access.</summary>
	private static IEnumerable<Microsoft.CodeAnalysis.Text.TextSpan> BareNames( Microsoft.CodeAnalysis.SyntaxNode root, string name ) =>
		root.DescendantNodes()
			.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>()
			.Where( node => node.Identifier.ValueText == name && node.Parent switch
			{
				Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax qualified => qualified.Right != node,
				Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax access => access.Name != node,
				Microsoft.CodeAnalysis.CSharp.Syntax.AliasQualifiedNameSyntax alias => alias.Name != node,
				_ => true
			} )
			.Select( node => node.Identifier.Span );

	private void PublishDiagnostics( Document document )
	{
		var diagnostics = new JsonArray();
		var hasError = false;
		EditorAnalysis? analysis = null;
		try
		{
			analysis = document.Analyze( _host! );
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// Report it on the file instead of leaving its old diagnostics up and stopping the other files' refresh.
			Log( $"Could not analyze {document.Path}: {e}" );
			hasError = true;
			diagnostics.Add( new JsonObject
			{
				["range"] = document.Lines.Range( 0, 0 ),
				["severity"] = 2,
				["code"] = "analysis-failed",
				["source"] = "breen",
				["message"] = $"This file could not be analyzed, so its errors are not shown: {e.Message}"
			} );
		}

		foreach ( var diagnostic in analysis?.Diagnostics ?? [] )
		{
			var severity = diagnostic.Severity.ToString() switch { "Error" => 1, "Warning" => 2, _ => 3 };
			hasError |= severity == 1;
			diagnostics.Add( new JsonObject
			{
				// A diagnostic can point at a missing token, so give empty spans a visible width.
				["range"] = document.Lines.Range( diagnostic.Span.Start, Math.Max( 1, diagnostic.Span.Length ) ),
				["severity"] = severity,
				["code"] = diagnostic.Code,
				["source"] = "breen",
				["message"] = diagnostic.Message
			} );
		}

		// Names the editor pass found ambiguous are errors where they are written bare. Qualified uses
		// such as Component.IPressable.Event are fine; see EditorSafeResolver.
		foreach ( var (name, message) in analysis is null ? [] : document.Ambiguities )
		{
			foreach ( var span in BareNames( document.Root, name ) )
			{
				hasError = true;
				diagnostics.Add( new JsonObject
				{
					["range"] = document.Lines.Range( span.Start, span.Length ),
					["severity"] = 1,
					["code"] = EditorSafeResolver.Ambiguous,
					["source"] = "breen",
					["message"] = message
				} );
			}
		}

		if ( !hasError )
		{
			if ( _warnUnresolved )
			{
				foreach ( var (name, spans) in _host!.UnresolvedNames( document.Text ) )
				{
					foreach ( var span in spans )
					{
						diagnostics.Add( new JsonObject
						{
							["range"] = document.Lines.Range( span.Start, Math.Max( 1, span.Length ) ),
							["severity"] = 2,
							["code"] = "unresolved-name",
							["source"] = "breen",
							["message"] = $"'{name}' is not defined. An unknown name is read as an external input, which a script file never receives, so this fails when the file runs."
						} );
					}
				}
			}

			if ( _host!.Failures.TryGetValue( document.Path, out var reason ) )
			{
				diagnostics.Add( new JsonObject
				{
					["range"] = document.Lines.Range( 0, 0 ),
					["severity"] = 2,
					["code"] = "not-published",
					["source"] = "breen",
					["message"] = $"This file's declarations could not be published alongside the other scripts: {reason}"
				} );
			}
		}

		var json = diagnostics.ToJsonString();
		if ( document.PublishedUri is not null && document.PublishedUri != document.Uri )
		{
			// The same file was reported under a different spelling of its URI before it was opened or closed.
			if ( document.PublishedDiagnostics is not (null or "[]") )
			{
				_rpc.Notify( "textDocument/publishDiagnostics", new JsonObject { ["uri"] = document.PublishedUri, ["diagnostics"] = new JsonArray() } );
			}
			document.PublishedDiagnostics = null;
		}

		if ( json == document.PublishedDiagnostics || (document.PublishedDiagnostics is null && json == "[]") )
		{
			document.PublishedUri = document.Uri;
			document.PublishedDiagnostics = json;
			return;
		}

		document.PublishedUri = document.Uri;
		document.PublishedDiagnostics = json;
		_rpc.Notify( "textDocument/publishDiagnostics", new JsonObject { ["uri"] = document.Uri, ["diagnostics"] = diagnostics } );
	}

	private JsonNode? Completion( JsonNode? parameters )
	{
		if ( _host is null || Find( parameters ) is not { } document ) return null;
		var offset = document.Lines.Offset( parameters?["position"] );
		var shadow = document.Queries( _host );
		var caret = shadow.Map( offset );
		var analysis = shadow.Analysis;
		var source = shadow.Source;

		// "value." followed by another statement on the next line parses as one broken declaration,
		// and Breen then suggests types. Ending the statement at the caret restores member suggestions.
		if ( caret > 0 && source[caret - 1] == '.' && RestOfLineIsBlank( source, caret ) )
		{
			source = source.Insert( caret, ";" );
			analysis = _host.Analyze( source, document.Path );
		}

		var list = analysis.GetCompletions( caret );
		var (start, length) = shadow.Unmap( list.ReplacementSpan );
		var range = document.Lines.Range( start, length );
		var candidates = new List<CompletionItem>();

		// A bare name inside a component method may be one of its own or inherited members.
		var wordStart = list.ReplacementSpan.Start;
		if ( (wordStart == 0 || source[wordStart - 1] != '.') && Shadow.IsInInstanceBody( document.Root, offset ) )
		{
			try
			{
				var qualified = source.Insert( wordStart, "this." );
				var qualifiedCaret = caret + 5;
				if ( wordStart == caret && RestOfLineIsBlank( qualified, qualifiedCaret ) ) qualified = qualified.Insert( qualifiedCaret, ";" );
				var members = _host.Analyze( qualified, document.Path ).GetCompletions( qualifiedCaret );
				candidates.AddRange( members.Items.Where( item => item.Kind == EditorSymbolKind.Member ) );
			}
			catch ( Exception e ) when ( e is not OutOfMemoryException )
			{
			}
		}
		candidates.AddRange( list.Items );

		var items = new JsonArray();
		var index = 0;
		// Overloads arrive as separate entries with the same label; show each name once.
		foreach ( var group in candidates.GroupBy( item => (item.Label, item.Kind) ) )
		{
			var item = group.First();
			var detail = item.Detail ?? "";
			// The word being typed comes back as an undefined input; that is not a suggestion.
			if ( item.Kind == EditorSymbolKind.Input && detail.StartsWith( "unknown ", StringComparison.Ordinal ) ) continue;

			var overloads = group.Count();
			var entry = new JsonObject
			{
				["label"] = item.Label,
				["kind"] = CompletionKind( item ),
				["detail"] = overloads > 1 ? $"{detail} (+{overloads - 1} overload{(overloads > 2 ? "s" : "")})" : detail,
				["sortText"] = index++.ToString( "D4" ),
				["filterText"] = item.Label,
				["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = item.InsertText ?? item.Label }
			};
			if ( CleanDescription( item.Description ) is { Length: > 0 } description )
			{
				entry["documentation"] = new JsonObject { ["kind"] = "markdown", ["value"] = description };
			}
			items.Add( entry );
		}

		// Breen caps and prefix-filters its results, so ask again as the word changes.
		return new JsonObject { ["isIncomplete"] = true, ["items"] = items };
	}

	private static bool RestOfLineIsBlank( string source, int offset )
	{
		for ( var i = offset; i < source.Length && source[i] is not ('\n' or '\r'); i++ )
		{
			if ( !char.IsWhiteSpace( source[i] ) ) return false;
		}
		return true;
	}

	private static int CompletionKind( CompletionItem item ) => item.Kind switch
	{
		EditorSymbolKind.Input => 6,
		EditorSymbolKind.Local => item.Detail?.Contains( '(' ) == true ? 3 : 6,
		EditorSymbolKind.Type => item.Type switch
		{
			{ IsEnum: true } => 13,
			{ IsInterface: true } => 8,
			{ IsValueType: true } => 22,
			_ => 7
		},
		EditorSymbolKind.Member => item.Detail?.Contains( '(' ) == true ? 2 : item.Type is { IsEnum: true } && item.Detail?.Contains( ' ' ) != true ? 20 : 10,
		EditorSymbolKind.Keyword => 14,
		EditorSymbolKind.Literal => 21,
		EditorSymbolKind.Namespace => 9,
		_ => 1
	};

	[GeneratedRegex( @"<br\s*/?>", RegexOptions.IgnoreCase )]
	private static partial Regex LineBreakTag();

	[GeneratedRegex( @"<pre>\s*<code[^>]*>(.*?)</code>\s*</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline )]
	private static partial Regex CodeBlock();

	[GeneratedRegex( @"</?(c|code)>", RegexOptions.IgnoreCase )]
	private static partial Regex CodeTag();

	[GeneratedRegex( @"<[^>]+>" )]
	private static partial Regex AnyTag();

	/// <summary>Engine descriptions are HTML fragments; reduce them to markdown-friendly text.</summary>
	private static string CleanDescription( string? description )
	{
		if ( string.IsNullOrWhiteSpace( description ) ) return "";
		var text = CodeBlock().Replace( description, match => $"\n```csharp\n{match.Groups[1].Value.Trim( '\r', '\n' )}\n```\n" );
		text = LineBreakTag().Replace( text, "\n\n" );
		text = CodeTag().Replace( text, "`" );
		text = AnyTag().Replace( text, "" );
		return WebUtility.HtmlDecode( text ).Trim();
	}

	private JsonNode? Hover( JsonNode? parameters )
	{
		if ( _host is null || Find( parameters ) is not { } document ) return null;
		var offset = document.Lines.Offset( parameters?["position"] );
		if ( SymbolAt( document, offset ) is not { } found ) return null;

		var symbol = found.Symbol;
		var detail = string.IsNullOrEmpty( symbol.Detail ) ? symbol.Name : symbol.Detail;
		var label = symbol.Kind switch
		{
			EditorSymbolKind.Input => Shadow.IsUnknown( symbol ) ? null : "input",
			EditorSymbolKind.Local => detail.Contains( '(' ) ? "function" : "local",
			EditorSymbolKind.Type => "type",
			EditorSymbolKind.Member => Shadow.IsUnknown( symbol ) ? null : "member",
			EditorSymbolKind.Namespace => "namespace",
			_ => null
		};
		if ( label is null ) return null;

		var value = $"```csharp\n({label}) {detail}\n```";
		if ( CleanDescription( symbol.Description ) is { Length: > 0 } description ) value += $"\n\n{description}";

		return new JsonObject
		{
			["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = value },
			["range"] = document.Lines.Range( found.Start, found.Length )
		};
	}

	private sealed record Resolved( EditorSymbol Symbol, int Start, int Length, (int Start, int Length)? Declaration );

	/// <summary>The symbol under the caret, or the one ending at it, with spans in the document as written.</summary>
	private Resolved? SymbolAt( Document document, int offset )
	{
		var shadow = document.Queries( _host! );
		var caret = shadow.Map( offset );
		var symbol = caret < shadow.Source.Length ? shadow.Analysis.GetSymbol( caret ) : null;
		symbol ??= caret > 0 ? shadow.Analysis.GetSymbol( caret - 1 ) : null;
		if ( symbol is null ) return null;

		var (start, length) = shadow.Unmap( symbol.Span );
		return new Resolved( symbol, start, length, symbol.Declaration is { } declaration ? shadow.Unmap( declaration ) : null );
	}

	private JsonNode? SignatureHelp( JsonNode? parameters )
	{
		if ( _host is null || Find( parameters ) is not { } document ) return null;
		var offset = document.Lines.Offset( parameters?["position"] );
		var shadow = document.Queries( _host );
		if ( shadow.Analysis.GetSignatureHelp( shadow.Map( offset ) ) is not { } help || help.Overloads.Count == 0 ) return null;

		var signatures = new JsonArray();
		var firstApplicable = -1;
		for ( var i = 0; i < help.Overloads.Count; i++ )
		{
			var overload = help.Overloads[i];
			var active = help.GetParameterIndex( i );
			if ( active >= 0 && firstApplicable < 0 ) firstApplicable = i;

			var parameterList = new JsonArray();
			foreach ( var span in overload.Parameters )
			{
				parameterList.Add( new JsonObject { ["label"] = new JsonArray( span.Start, span.Start + span.Length ) } );
			}

			var signature = new JsonObject { ["label"] = overload.Text, ["parameters"] = parameterList };
			if ( active >= 0 ) signature["activeParameter"] = active;
			signatures.Add( signature );
		}

		// Keep the overload the user stepped to while they continue typing arguments.
		var selected = firstApplicable < 0 ? 0 : firstApplicable;
		if ( parameters?["context"]?["activeSignatureHelp"]?["activeSignature"] is JsonValue previous
			&& previous.TryGetValue<int>( out var chosen ) && chosen >= 0 && chosen < help.Overloads.Count
			&& parameters["context"]?["isRetrigger"]?.GetValue<bool>() == true && help.GetParameterIndex( chosen ) >= 0 )
		{
			selected = chosen;
		}

		return new JsonObject
		{
			["signatures"] = signatures,
			["activeSignature"] = selected,
			["activeParameter"] = Math.Max( 0, help.GetParameterIndex( selected ) )
		};
	}

	private JsonNode? Definition( JsonNode? parameters )
	{
		if ( _host is null || Find( parameters ) is not { } document ) return null;
		var offset = document.Lines.Offset( parameters?["position"] );
		if ( SymbolAt( document, offset ) is not { } found || string.IsNullOrEmpty( found.Symbol.Name ) ) return null;
		var symbol = found.Symbol;

		// Breen knows declarations in this file. The span has no file attached, so check that it really names the symbol here.
		if ( found.Declaration is { } declared && declared.Start >= 0 && declared.Start + declared.Length <= document.Text.Length
			&& document.Text.AsSpan( declared.Start, declared.Length ).SequenceEqual( symbol.Name ) )
		{
			return new JsonArray( new JsonObject { ["uri"] = document.Uri, ["range"] = document.Lines.Range( declared.Start, declared.Length ) } );
		}

		// Engine types and members have no source here; only look for declarations written in scripts.
		if ( symbol.Kind is not (EditorSymbolKind.Local or EditorSymbolKind.Type or EditorSymbolKind.Member or EditorSymbolKind.Input) ) return null;
		var wantMember = symbol.Kind == EditorSymbolKind.Member;

		var locations = new JsonArray();
		foreach ( var other in _documents.Values.OrderBy( other => other == document ? 0 : 1 ) )
		{
			foreach ( var declaration in Declarations.Flatten( other.Declarations ) )
			{
				if ( declaration.Name != symbol.Name || declaration.IsMember != wantMember ) continue;
				locations.Add( new JsonObject { ["uri"] = other.Uri, ["range"] = other.Lines.Range( declaration.NameStart, declaration.NameLength ) } );
			}
		}
		return locations.Count == 0 ? null : locations;
	}

	private JsonNode? DocumentSymbols( JsonNode? parameters )
	{
		if ( Find( parameters ) is not { } document ) return null;
		return ToSymbols( document, document.Declarations );
	}

	private static JsonArray ToSymbols( Document document, List<Declaration> declarations )
	{
		var result = new JsonArray();
		foreach ( var declaration in declarations )
		{
			var symbol = new JsonObject
			{
				["name"] = declaration.Name,
				["kind"] = declaration.Kind,
				["range"] = document.Lines.Range( declaration.Start, declaration.Length ),
				["selectionRange"] = document.Lines.Range( declaration.NameStart, declaration.NameLength )
			};
			if ( declaration.Detail.Length > 0 ) symbol["detail"] = declaration.Detail;
			if ( declaration.Children.Count > 0 ) symbol["children"] = ToSymbols( document, declaration.Children );
			result.Add( symbol );
		}
		return result;
	}
}
