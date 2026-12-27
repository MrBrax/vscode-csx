using System.Reflection;
using Breen;

namespace SboxCsx;

/// <summary>
/// Recreates the script environment of a running s&amp;box game without starting the engine: the engine's
/// own type catalog and script resolver decide what a script may see, and Breen does the analysis.
/// Nothing here executes script startup code. Everything is thread-affine; use it from one thread.
/// </summary>
internal sealed class EngineHost
{
	private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	private readonly IResolver _resolver;
	private readonly ScriptSystemOptions _options;
	private ScriptSystem _runtime;
	private ScriptModule _module;
	private readonly Action<Assembly> _registerScripts;
	private readonly Action<Assembly> _unregisterScripts;
	private Assembly? _scripts;

	/// <summary>Problems met while building the catalog. The server still runs with whatever loaded.</summary>
	public List<string> Warnings { get; } = [];

	/// <summary>The engine's Breen version, for the log.</summary>
	public string BreenVersion { get; }

	/// <summary>
	/// Says why the installed Breen cannot be used, or null when it can. Looks types up by name so that
	/// an old install produces an explanation and not a type load failure.
	/// </summary>
	public static string? FindIncompatibility()
	{
		var breen = typeof( ScriptDocument ).Assembly;
		var version = breen.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split( '+' )[0] ?? "unknown";
		var missing = new[] { "Breen.ScriptModule", "Breen.ScriptFileChange", "Breen.IScriptTypeResolver", "Breen.EditorAnalysis" }
			.Where( name => breen.GetType( name ) is null ).ToArray();
		return missing.Length == 0 ? null
			: $"This s&box install has an older script compiler (Breen {version}) from before script files were supported.";
	}

	public EngineHost( string managedDirectory, IEnumerable<string> extraAssemblies )
	{
		BreenVersion = typeof( ScriptSystem ).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
			?? typeof( ScriptSystem ).Assembly.GetName().Version?.ToString() ?? "unknown";

		var system = Load( managedDirectory, "Sandbox.System" );
		var reflection = Load( managedDirectory, "Sandbox.Reflection" );
		var engine = Load( managedDirectory, "Sandbox.Engine" );

		// Mirrors Game.InitTypeLibrary in the engine.
		var libraryType = reflection.GetType( "Sandbox.Internal.TypeLibrary", true )!;
		// The constructor has gained optional parameters over time (onDemandBaseType); take the defaults.
		var constructor = libraryType.GetConstructors( Any & ~BindingFlags.Static )
			.Where( ctor => ctor.GetParameters().All( parameter => parameter.IsOptional ) )
			.MinBy( ctor => ctor.GetParameters().Length )
			?? throw new MissingMethodException( "TypeLibrary constructor without required parameters" );
		var library = constructor.Invoke( constructor.GetParameters().Select( parameter => parameter.DefaultValue ).ToArray() );
		var addAssembly = libraryType.GetMethod( "AddAssembly", Any, [typeof( Assembly ), typeof( bool )] )
			?? throw new MissingMethodException( "TypeLibrary.AddAssembly" );
		var removeAssembly = libraryType.GetMethod( "RemoveAssembly", Any, [typeof( Assembly )] )
			?? throw new MissingMethodException( "TypeLibrary.RemoveAssembly" );
		_registerScripts = assembly => addAssembly.Invoke( library, [assembly, true] );
		_unregisterScripts = assembly => removeAssembly.Invoke( library, [assembly] );

		try
		{
			var rpc = engine.GetType( "Sandbox.RpcAttribute" );
			var field = libraryType.GetField( "ShouldExposePrivateMember", Any );
			if ( rpc is not null && field is not null )
			{
				field.SetValue( library, (Func<MemberInfo, bool>)(member => member.IsDefined( rpc, true )) );
			}
		}
		catch ( Exception e )
		{
			Warnings.Add( $"Could not mirror RPC member exposure: {e.Message}" );
		}

		libraryType.GetMethod( "AddIntrinsicTypes", Any )!.Invoke( library, null );

		foreach ( var name in new[] { "Sandbox.System", "Sandbox.Filesystem", "Sandbox.Reflection", "Sandbox.Engine", "Facepunch.ActionGraphs", "Sandbox.Mounting" } )
		{
			// Sandbox.Mounting only exists in newer builds.
			if ( name == "Sandbox.Mounting" && !File.Exists( Path.Combine( managedDirectory, name + ".dll" ) ) ) continue;
			AddAssembly( () => Load( managedDirectory, name ), false, name );
		}

		// Compiled game code (the base addon, the project's own C#) is fully visible to scripts.
		var extras = extraAssemblies.ToArray();
		foreach ( var path in extras )
		{
			try { AssemblyResolver.Register( path ); }
			catch ( Exception e ) { Warnings.Add( $"Could not read {path}: {e.Message}" ); }
		}
		foreach ( var path in extras )
		{
			AddAssembly( () => AssemblyResolver.LoadExtra( path ), true, path );
		}

		void AddAssembly( Func<Assembly> load, bool dynamic, string label )
		{
			try
			{
				addAssembly.Invoke( library, [load(), dynamic] );
			}
			catch ( Exception e )
			{
				Warnings.Add( $"Could not add {label} to the type catalog: {Unwrap( e ).Message}" );
			}
		}

		var resolverType = engine.GetType( "Sandbox.TypeLibraryScriptResolver", true )!;
		_resolver = EditorSafeResolver.Wrap( (IResolver)Activator.CreateInstance( resolverType, Any, null, [library], null )! );

		// Mirrors the engine's ScriptSystem constructor.
		var listedEnums = StaticPredicate<Type>( engine, "Sandbox.ScriptFrameworkApi", "RequiresListedEnumFields" );
		var denied = StaticPredicate<MemberInfo>( engine, "Sandbox.TypeLibraryScriptResolver", "IsDenied" );
		_options = new ScriptSystemOptions
		{
			Resolver = _resolver,
			DefaultNamespaces = ["Sandbox"],
			RequireListedEnumFields = listedEnums,
			PrimitiveMemberFilter = denied is null ? null : member => !denied( member ),
			CacheCapacity = 256,
			GlobalStaticTypes = Types( engine.GetType( "Sandbox.Internal.GlobalGameNamespace" ) ),
			ExtensionTypes = Types( system.GetType( "Sandbox.SandboxSystemExtensions" ), typeof( Enumerable ),
				system.GetType( "MathX" ) ?? system.GetType( "Sandbox.MathX" ), engine.GetType( "Sandbox.SandboxGameExtensions" ),
				typeof( CollectionExtensions ), typeof( MemoryExtensions ),
				typeof( System.Net.Http.Json.HttpContentJsonExtensions ), typeof( System.Text.Json.JsonSerializer ) )
		};

		(_runtime, _module) = CreateModule();
	}

	private static Type[] Types( params Type?[] types ) => types.Where( type => type is not null ).ToArray()!;

	/// <summary>An internal static <c>bool Name(T)</c> on an engine type, or null when this build has none.</summary>
	private Func<T, bool>? StaticPredicate<T>( Assembly assembly, string typeName, string methodName )
	{
		var method = assembly.GetType( typeName )?.GetMethod( methodName, Any, [typeof( T )] );
		if ( method is null || method.ReturnType != typeof( bool ) )
		{
			Warnings.Add( $"{typeName}.{methodName} not found; scripts may see members the game hides." );
			return null;
		}
		return method.CreateDelegate<Func<T, bool>>();
	}

	private static Assembly Load( string managedDirectory, string name ) =>
		System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath( Path.Combine( managedDirectory, name + ".dll" ) );

	private static Exception Unwrap( Exception e )
	{
		while ( e is TargetInvocationException or AggregateException && e.InnerException is not null ) e = e.InnerException;
		return e;
	}

	private (ScriptSystem, ScriptModule) CreateModule()
	{
		var runtime = new ScriptSystem( _options );
		runtime.SetStore( "global", new ScriptStore() );
		// Mirrors the engine's ScriptSystem.CreateModule: published types join the type catalog, which is what
		// approves the constructors and members that scripts in other files derive from and use.
		ScriptModule module = null!;
		module = new ScriptModule( runtime, assemblyOptions: new ScriptAssemblyOptions
		{
			Name = "Sandbox.Game.Scripts",
			ReuseUnchangedAssembly = true,
			AssemblyChanged = ( _, incoming ) =>
			{
				UnregisterScripts();
				if ( incoming is not null ) _registerScripts( _scripts = incoming );
				module.InvalidateAssemblyBindings();
			}
		} );
		module.SetStartupStore( "local", new ScriptStore() );
		return (runtime, module);
	}

	/// <summary>Takes the published script types back out of the type catalog.</summary>
	private void UnregisterScripts()
	{
		if ( _scripts is null ) return;
		_unregisterScripts( _scripts );
		_scripts = null;
	}

	private readonly Dictionary<string, string> _published = new( StringComparer.Ordinal );

	/// <summary>Files whose current source could not be published, with the reason.</summary>
	public Dictionary<string, string> Failures { get; } = new( StringComparer.Ordinal );

	/// <summary>
	/// Brings the published declarations in line with the given files so they can refer to each other.
	/// Startup code never runs. A file that fails to compile keeps its last good version and is listed in Failures.
	/// Returns whether anything was published.
	/// </summary>
	public bool Sync( IReadOnlyDictionary<string, string> files )
	{
		var changes = new List<(string Path, string? Source)>();
		foreach ( var (path, source) in files.OrderBy( pair => pair.Key, StringComparer.Ordinal ) )
		{
			if ( !_published.TryGetValue( path, out var previous ) || previous != source ) changes.Add( (path, source) );
			else Failures.Remove( path ); // A rejected edit was undone.
		}
		foreach ( var path in _published.Keys.Where( path => !files.ContainsKey( path ) ).ToArray() )
		{
			changes.Add( (path, null) );
		}
		foreach ( var path in Failures.Keys.Where( path => !files.ContainsKey( path ) ).ToArray() )
		{
			Failures.Remove( path );
		}

		if ( changes.Count == 0 ) return false;

		// One batch lets files depend on each other in any order.
		if ( TryApply( changes, out var error ) )
		{
			foreach ( var (path, _) in changes ) Failures.Remove( path );
			return true;
		}

		if ( NeedsRebuild( error ) )
		{
			Rebuild( files );
			return true;
		}

		// A broken file rejects the whole batch. Publish what we can, one by one, retrying while
		// progress is made so a file can come after the one it depends on.
		var published = false;
		var pending = changes;
		for ( var progress = true; progress && pending.Count > 0; )
		{
			progress = false;
			foreach ( var change in pending.ToArray() )
			{
				if ( TryApply( [change], out error ) )
				{
					pending.Remove( change );
					Failures.Remove( change.Path );
					progress = published = true;
				}
				else if ( NeedsRebuild( error ) )
				{
					Rebuild( files );
					return true;
				}
				else if ( change.Source is not null )
				{
					Failures[change.Path] = error!.Message;
				}
			}
		}

		return published;
	}

	/// <summary>
	/// Whether the module cannot take an update that a fresh one can. To protect live instances, Breen refuses
	/// to remove, rename or reshape a type that another published type is built on. There are no instances
	/// here, and the files that still use the old type should show errors.
	/// </summary>
	private bool NeedsRebuild( Exception? error ) => _module.IsFaulted || error is ScriptException { Code: "SCR_DEPENDENCY" };

	private bool TryApply( IReadOnlyList<(string Path, string? Source)> changes, out Exception? error )
	{
		try
		{
			_module.ApplyBatch( changes.Select( change => change.Source is null
				? ScriptFileChange.Remove( change.Path )
				: _published.ContainsKey( change.Path )
					? ScriptFileChange.Replace( ScriptDocument.Parse( change.Source, change.Path ) )
					: ScriptFileChange.Add( ScriptDocument.Parse( change.Source, change.Path ) ) ).ToArray() );
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			error = Unwrap( e );
			return false;
		}

		// Removing the last declaration leaves no assembly, and no callback to say so.
		if ( _module.Assembly is null && _scripts is not null )
		{
			UnregisterScripts();
			_runtime.InvalidateBindings();
		}

		foreach ( var (path, source) in changes )
		{
			if ( source is null ) _published.Remove( path );
			else _published[path] = source;
		}
		error = null;
		return true;
	}

	/// <summary>Starts over with a fresh module, for when the current one cannot accept the files as they are.</summary>
	private void Rebuild( IReadOnlyDictionary<string, string> files )
	{
		try { _module.Dispose(); } catch { /* being discarded anyway */ }
		UnregisterScripts();
		(_runtime, _module) = CreateModule();
		var lastGood = new Dictionary<string, string>( _published, StringComparer.Ordinal );
		_published.Clear();
		Failures.Clear();

		var pending = files.OrderBy( pair => pair.Key, StringComparer.Ordinal ).Select( pair => (pair.Key, (string?)pair.Value) ).ToList();
		if ( TryApply( pending, out _ ) ) return;

		for ( var progress = true; progress && pending.Count > 0 && !_module.IsFaulted; )
		{
			progress = false;
			foreach ( var change in pending.ToArray() )
			{
				if ( TryApply( [change], out var error ) )
				{
					pending.Remove( change );
					Failures.Remove( change.Item1 );
					progress = true;
				}
				else
				{
					Failures[change.Item1] = error!.Message;
					if ( _module.IsFaulted ) break;
				}
			}
		}

		// A file that is broken right now keeps its last good version, as it does in Sync.
		foreach ( var (path, _) in pending )
		{
			if ( _module.IsFaulted ) break;
			if ( lastGood.TryGetValue( path, out var source ) ) TryApply( [(path, source)], out _ );
		}
	}

	/// <summary>
	/// Names the source uses that nothing defines. Breen treats those as external inputs, which a script
	/// file never receives, so they fail when the file runs.
	/// </summary>
	public IReadOnlyDictionary<string, IReadOnlyList<SourceSpan>> UnresolvedNames( string source )
	{
		try
		{
			return _module.Analyze( ScriptDocument.Parse( source ) ).Inputs;
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			return new Dictionary<string, IReadOnlyList<SourceSpan>>();
		}
	}

	/// <summary>Editor snapshot of one source in the environment of the published files.</summary>
	public EditorAnalysis Analyze( string source, string? filePath = null )
	{
		var document = filePath is null ? ScriptDocument.Parse( source ) : ScriptDocument.Parse( source, filePath );
		return _module.AnalyzeEditor( document, null );
	}

	/// <summary>
	/// <see cref="Analyze"/>, with the short type names the editor pass found ambiguous (see
	/// <see cref="EditorSafeResolver"/>) and the engine's message for each.
	/// </summary>
	public (EditorAnalysis Analysis, Dictionary<string, string> Ambiguities) AnalyzeWithAmbiguities( string source, string? filePath = null )
	{
		var safe = _resolver as EditorSafeResolver;
		safe?.TakeAmbiguities();
		var analysis = Analyze( source, filePath );
		return (analysis, safe?.TakeAmbiguities() ?? new( StringComparer.Ordinal ));
	}
}
