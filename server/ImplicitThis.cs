using Breen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SboxCsx;

/// <summary>
/// Breen compiles members used without "this." inside a script class, but its editor queries do not
/// resolve them: hover, completion and parameter help come back empty for <c>WorldPosition.</c> in a component.
/// This builds a second copy of the source with "this." written out wherever that turns an unresolved
/// name into a real member, and answers editor queries from that copy. Diagnostics always come from
/// the source as written. If Breen starts resolving these names itself, nothing is rewritten.
/// </summary>
internal sealed class Shadow
{
	private const string Prefix = "this.";

	/// <summary>Offsets in the original source where the prefix was inserted, ascending.</summary>
	private readonly int[] _insertions;

	public EditorAnalysis Analysis { get; }
	public string Source { get; }

	private Shadow( EditorAnalysis analysis, string source, int[] insertions )
	{
		Analysis = analysis;
		Source = source;
		_insertions = insertions;
	}

	/// <summary>Original offset to shadow offset. A caret in front of a rewritten name stays in front of the name.</summary>
	public int Map( int offset )
	{
		var count = 0;
		while ( count < _insertions.Length && _insertions[count] <= offset ) count++;
		return offset + count * Prefix.Length;
	}

	/// <summary>Shadow offset back to the original source.</summary>
	public int Unmap( int offset )
	{
		var shift = 0;
		foreach ( var insertion in _insertions )
		{
			var start = insertion + shift;
			if ( offset >= start + Prefix.Length ) shift += Prefix.Length;
			else if ( offset > start ) return insertion; // Inside the inserted text itself.
			else break;
		}
		return offset - shift;
	}

	public (int Start, int Length) Unmap( SourceSpan span )
	{
		var start = Unmap( span.Start );
		return (start, Math.Max( 0, Unmap( span.Start + span.Length ) - start ));
	}

	public static Shadow Create( string source, EditorAnalysis analysis, CompilationUnitSyntax root, Func<string, EditorAnalysis> analyze )
	{
		var identity = new Shadow( analysis, source, [] );
		try
		{
			var candidates = Candidates( root, analysis );
			for ( var attempt = 0; attempt < 2 && candidates.Count > 0; attempt++ )
			{
				var rewritten = Rewrite( source, candidates );
				var shadow = new Shadow( analyze( rewritten ), rewritten, [.. candidates] );

				// Keep only the rewrites that Breen now recognizes as a member.
				var kept = candidates.Where( ( candidate, index ) =>
					shadow.Analysis.GetSymbol( candidate + (index + 1) * Prefix.Length ) is { Kind: EditorSymbolKind.Member } symbol && !IsUnknown( symbol ) ).ToList();
				if ( kept.Count == candidates.Count || attempt == 1 ) return kept.Count == 0 ? identity : shadow;
				candidates = kept;
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// The rewrite is a convenience. The source as written always remains usable.
		}
		return identity;
	}

	public static bool IsUnknown( EditorSymbol symbol ) => symbol.Detail?.StartsWith( "unknown ", StringComparison.Ordinal ) == true;

	private static string Rewrite( string source, List<int> insertions )
	{
		var builder = new System.Text.StringBuilder( source.Length + insertions.Count * Prefix.Length );
		var last = 0;
		foreach ( var insertion in insertions )
		{
			builder.Append( source, last, insertion - last ).Append( Prefix );
			last = insertion;
		}
		return builder.Append( source, last, source.Length - last ).ToString();
	}

	/// <summary>Names in instance member bodies that Breen's editor analysis left unresolved.</summary>
	private static List<int> Candidates( CompilationUnitSyntax root, EditorAnalysis analysis )
	{
		var result = new SortedSet<int>();
		foreach ( var body in InstanceBodies( root ) )
		{
			foreach ( var name in body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>() )
			{
				if ( name.IsMissing || name.Identifier.ValueText is "var" or "value" or "nameof" or "_" ) continue;
				if ( name.Parent is MemberAccessExpressionSyntax access && access.Name == name ) continue;
				if ( name.Parent is MemberBindingExpressionSyntax or NameColonSyntax or NameEqualsSyntax or QualifiedNameSyntax ) continue;
				if ( name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } initializer && initializer.Left == name ) continue;
				if ( SyntaxFacts.IsInNamespaceOrTypeContext( name ) ) continue;

				var symbol = analysis.GetSymbol( name.SpanStart );
				var unresolved = symbol is null || (symbol.Kind == EditorSymbolKind.Input && IsUnknown( symbol ));
				// "GameObject.Name" in a component means the GameObject property, as it does in C#.
				var shadowedByType = symbol is { Kind: EditorSymbolKind.Type } && name.Parent is MemberAccessExpressionSyntax receiver && receiver.Expression == name;
				if ( unresolved || shadowedByType ) result.Add( name.SpanStart );
			}
		}
		return [.. result];
	}

	private static IEnumerable<SyntaxNode> InstanceBodies( CompilationUnitSyntax root )
	{
		foreach ( var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>() )
		{
			if ( type.Modifiers.Any( SyntaxKind.StaticKeyword ) ) continue;
			foreach ( var member in type.Members )
			{
				if ( member.Modifiers.Any( SyntaxKind.StaticKeyword ) ) continue;
				switch ( member )
				{
					case BaseMethodDeclarationSyntax method:
						if ( method.Body is not null ) yield return method.Body;
						if ( method.ExpressionBody is not null ) yield return method.ExpressionBody;
						break;
					case PropertyDeclarationSyntax property:
						if ( property.ExpressionBody is not null ) yield return property.ExpressionBody;
						foreach ( var accessor in property.AccessorList?.Accessors ?? default )
						{
							if ( accessor.Body is not null ) yield return accessor.Body;
							if ( accessor.ExpressionBody is not null ) yield return accessor.ExpressionBody;
						}
						break;
				}
			}
		}
	}

	/// <summary>Whether an offset is inside the body of an instance member of a script class.</summary>
	public static bool IsInInstanceBody( CompilationUnitSyntax root, int offset ) =>
		InstanceBodies( root ).Any( body => body.SpanStart < offset && offset <= body.Span.End );
}
