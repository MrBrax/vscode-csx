using System.Diagnostics;

namespace SboxCsx;

/// <summary>
/// Command-line smoke test: analyzes every .csx under a folder (or one file) and prints the result.
/// Usage: --managed &lt;dir&gt; --probe &lt;file-or-folder&gt; [--assembly &lt;compiled game code.dll&gt;]...
/// </summary>
internal static class Probe
{
	private const string Marker = "/*?*/";

	public static int Run( string managed, string target, IReadOnlyList<string> assemblies )
	{
		var watch = Stopwatch.StartNew();
		var host = new EngineHost( managed, assemblies );
		Console.WriteLine( $"Breen {host.BreenVersion}, catalog ready in {watch.ElapsedMilliseconds} ms" );
		foreach ( var warning in host.Warnings ) Console.WriteLine( $"  warning: {warning}" );

		var paths = Directory.Exists( target )
			? Directory.GetFiles( target, "*.csx", SearchOption.AllDirectories )
			: [target];
		var files = paths.ToDictionary( path => path, File.ReadAllText );

		watch.Restart();
		host.Sync( files );
		var failures = host.Failures;
		Console.WriteLine( $"Published {files.Count - failures.Count}/{files.Count} files in {watch.ElapsedMilliseconds} ms" );
		foreach ( var (path, reason) in failures ) Console.WriteLine( $"  not published: {path}: {reason}" );

		foreach ( var (path, marked) in files )
		{
			// "/*?*/" markers name caret positions to query; they are removed before analysis.
			var carets = new List<int>();
			var source = marked;
			for ( var at = source.IndexOf( Marker, StringComparison.Ordinal ); at >= 0; at = source.IndexOf( Marker, StringComparison.Ordinal ) )
			{
				carets.Add( at );
				source = source.Remove( at, Marker.Length );
			}

			watch.Restart();
			var analysis = host.Analyze( source, path );
			Console.WriteLine();
			Console.WriteLine( $"== {path} ({watch.ElapsedMilliseconds} ms, {analysis.Diagnostics.Count} diagnostics)" );
			foreach ( var diagnostic in analysis.Diagnostics )
			{
				Console.WriteLine( $"  {diagnostic.Severity} {diagnostic.Code} @{diagnostic.Span.Start}+{diagnostic.Span.Length}: {diagnostic.Message}" );
			}

			foreach ( var (name, spans) in host.UnresolvedNames( source ) )
			{
				Console.WriteLine( $"  unresolved: {name} @{string.Join( ",", spans.Select( span => span.Start ) )}" );
			}

			foreach ( var at in carets )
			{
				var completions = analysis.GetCompletions( at );
				Console.WriteLine( $"  completions @{at} replace {completions.ReplacementSpan.Start}+{completions.ReplacementSpan.Length}: {completions.Items.Count} [{string.Join( ", ", completions.Items.Take( 12 ).Select( item => $"{item.Label}<{item.Kind}|{item.Detail}|{item.Description}>" ) )}]" );
				if ( at > 0 && analysis.GetSymbol( at - 1 ) is { } symbol )
				{
					Console.WriteLine( $"  symbol @{at - 1}: {symbol.Kind} {symbol.Name} : {symbol.Type?.Name} | {symbol.Detail} | {symbol.Description} | decl {symbol.Declaration}" );
				}
				if ( analysis.GetSignatureHelp( at ) is { } help )
				{
					Console.WriteLine( $"  signature @{at}: arg {help.Argument} of [{string.Join( " | ", help.Overloads.Select( overload => overload.Text ) )}]" );
				}
			}
		}

		return 0;
	}
}
