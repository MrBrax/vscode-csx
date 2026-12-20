using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace SboxCsx;

internal static class Program
{
	private static int Main( string[] args )
	{
		string? managed = null;
		string? probe = null;
		var assemblies = new List<string>();
		for ( var i = 0; i < args.Length; i++ )
		{
			if ( args[i] == "--managed" && i + 1 < args.Length ) managed = args[++i];
			else if ( args[i] == "--probe" && i + 1 < args.Length ) probe = args[++i];
			else if ( args[i] == "--assembly" && i + 1 < args.Length ) assemblies.Add( Path.GetFullPath( args[++i] ) );
		}

		if ( managed is null || !File.Exists( Path.Combine( managed, "Breen.dll" ) ) || !File.Exists( Path.Combine( managed, "Sandbox.Engine.dll" ) ) )
		{
			Console.Error.WriteLine( $"Not an s&box managed directory (Breen.dll and Sandbox.Engine.dll are required): '{managed}'" );
			return 2;
		}

		// Breen, Roslyn and the engine assemblies all come from the s&box install. This must be
		// registered before any method that mentions those types is JIT compiled.
		AssemblyResolver.Install( Path.GetFullPath( managed ) );
		return Run( Path.GetFullPath( managed ), probe, assemblies );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	private static int Run( string managed, string? probe, List<string> assemblies )
	{
		if ( probe is not null ) return Probe.Run( managed, probe, assemblies );

		// The protocol owns stdout. Engine code that logs to the console must not corrupt it.
		var output = Console.OpenStandardOutput();
		Console.SetOut( Console.Error );

		return new LanguageServer( managed, Console.OpenStandardInput(), output ).Run();
	}
}

/// <summary>
/// Finds engine assemblies in the s&amp;box install and compiled project assemblies by name.
/// Project assemblies are loaded from memory so the editor can keep rewriting its cache on disk.
/// </summary>
internal static class AssemblyResolver
{
	private static string _managed = "";
	private static readonly Dictionary<string, string> ExtraPaths = new( StringComparer.OrdinalIgnoreCase );
	private static readonly Dictionary<string, Assembly> ExtraLoaded = new( StringComparer.OrdinalIgnoreCase );
	private static readonly List<string> FallbackFolders = [];

	public static void Install( string managed )
	{
		_managed = managed;
		AssemblyLoadContext.Default.Resolving += ( context, name ) =>
		{
			if ( name.Name is null ) return null;
			var path = Path.Combine( _managed, name.Name + ".dll" );
			if ( File.Exists( path ) ) return context.LoadFromAssemblyPath( path );
			lock ( ExtraPaths )
			{
				if ( ExtraPaths.TryGetValue( name.Name, out var extra ) ) return LoadExtra( extra );
				foreach ( var folder in FallbackFolders )
				{
					var candidate = Path.Combine( folder, name.Name + ".dll" );
					if ( File.Exists( candidate ) ) return LoadExtra( candidate );
				}
				return null;
			}
		};
	}

	/// <summary>A build output folder to search for references that nothing else provides.</summary>
	public static void RegisterFallbackFolder( string folder )
	{
		lock ( ExtraPaths )
		{
			if ( !FallbackFolders.Contains( folder, StringComparer.OrdinalIgnoreCase ) ) FallbackFolders.Add( folder );
		}
	}

	/// <summary>Makes a compiled project assembly resolvable by its assembly name.</summary>
	public static void Register( string path )
	{
		lock ( ExtraPaths )
		{
			ExtraPaths[AssemblyName.GetAssemblyName( path ).Name ?? Path.GetFileNameWithoutExtension( path )] = path;
		}
	}

	public static Assembly LoadExtra( string path )
	{
		lock ( ExtraPaths )
		{
			if ( ExtraLoaded.TryGetValue( path, out var assembly ) ) return assembly;
			assembly = AssemblyLoadContext.Default.LoadFromStream( new MemoryStream( File.ReadAllBytes( path ) ) );
			ExtraLoaded[path] = assembly;
			return assembly;
		}
	}
}
