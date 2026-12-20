using System.Diagnostics;
using System.Reflection;
using Breen;

namespace SboxCsx;

/// <summary>
/// Wraps the engine's script resolver so one ambiguous short type name cannot take down a whole editor analysis.
/// </summary>
/// <remarks>
/// Breen's editor pass (<c>EditorBuilder.Symbol</c>) resolves every identifier token on its own, so the
/// <c>Bone</c> in <c>BoneCollection.Bone</c> is also looked up as a bare name. When another loaded type nests
/// a <c>Bone</c> too (say a game's <c>Marionette.Bone</c>), the engine's name index throws
/// SCR_TYPE_AMBIGUOUS, Breen does not catch it, and the file gets no analysis at all, though it compiles.
/// Only inside that editor pass (symbols, hover, completion) is the ambiguity read as "no type here". The
/// compiler resolves outside it, but some declarations (script-level function parameters) are only resolved
/// in the editor pass, so the names read this way are kept in <see cref="Ambiguities"/> for the server to
/// report where they are written bare.
/// </remarks>
internal sealed class EditorSafeResolver( IScriptTypeResolver inner, IEditorMetadata metadata ) : IScriptTypeResolver, IEditorMetadata
{
	public const string Ambiguous = "SCR_TYPE_AMBIGUOUS";

	/// <summary>Short names found ambiguous in the editor pass since the last <see cref="TakeAmbiguities"/>, with the engine's message.</summary>
	private readonly Dictionary<string, string> _ambiguities = new( StringComparer.Ordinal );

	public Dictionary<string, string> TakeAmbiguities()
	{
		var taken = new Dictionary<string, string>( _ambiguities, StringComparer.Ordinal );
		_ambiguities.Clear();
		return taken;
	}

	/// <summary>The engine's resolver wrapped, or as it is when it lacks the interfaces Breen's editor uses.</summary>
	public static IResolver Wrap( IResolver resolver ) =>
		resolver is IScriptTypeResolver types && resolver is IEditorMetadata editor ? new EditorSafeResolver( types, editor ) : resolver;

	public Type? ResolveType( string name, ResolveFilter filter )
	{
		try { return inner.ResolveType( name, filter ); }
		catch ( ScriptException e ) when ( e.Code == Ambiguous && InEditorPass() ) { return Swallow( name, e ); }
	}

	public Type? ResolveTypeFallback( string name, ResolveFilter filter )
	{
		try { return inner.ResolveTypeFallback( name, filter ); }
		catch ( ScriptException e ) when ( e.Code == Ambiguous && InEditorPass() ) { return Swallow( name, e ); }
	}

	public void GetMembers( Type type, List<MemberInfo> members ) => inner.GetMembers( type, members );
	public void GetBaseMembers( Type type, List<MemberInfo> members ) => inner.GetBaseMembers( type, members );
	public IEnumerable<Type> GetMarkerInterfaces( Type baseType, IReadOnlySet<string> overrides ) => inner.GetMarkerInterfaces( baseType, overrides );

	public string? GetDescription( MemberInfo member ) => metadata.GetDescription( member );
	public IEnumerable<EditorType> GetTypes() => metadata.GetTypes();
	public IEnumerable<EditorMember> GetMembers( Type targetType, bool isStatic ) => metadata.GetMembers( targetType, isStatic );

	private Type? Swallow( string name, ScriptException e )
	{
		_ambiguities.TryAdd( name, e.Message );
		return null;
	}

	/// <summary>Only reached when a lookup is ambiguous, so walking the stack costs nothing in the common case.</summary>
	private static bool InEditorPass() =>
		new StackTrace( false ).GetFrames().Any( frame =>
			frame.GetMethod()?.DeclaringType?.FullName?.StartsWith( "Breen.EditorBuilder", StringComparison.Ordinal ) == true );
}
