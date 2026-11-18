using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SboxCsx;

/// <summary>A declaration in a script, for the outline and for navigating between files.</summary>
internal sealed record Declaration( string Name, int Kind, string Detail, int Start, int Length, int NameStart, int NameLength, bool IsMember )
{
	public List<Declaration> Children { get; } = [];
}

/// <summary>Purely syntactic declaration outline. Breen decides meaning; this only finds where things are written.</summary>
internal static class Declarations
{
	// Protocol SymbolKind values.
	private const int Class = 5, Method = 6, Property = 7, Field = 8, Constructor = 9, Enum = 10,
		Interface = 11, Function = 12, Variable = 13, Constant = 14, EnumMember = 22, Struct = 23;

	private static readonly CSharpParseOptions Options = new( LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Script );

	public static CompilationUnitSyntax ParseTree( string source ) => CSharpSyntaxTree.ParseText( source, Options ).GetCompilationUnitRoot();

	public static List<Declaration> Parse( CompilationUnitSyntax root )
	{
		var result = new List<Declaration>();
		try
		{
			foreach ( var member in root.Members ) Add( member, result, false );
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// An outline is a convenience; never let a parser surprise take the server down.
		}
		return result;
	}

	private static void Add( SyntaxNode node, List<Declaration> into, bool isMember )
	{
		switch ( node )
		{
			case GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax function }:
				into.Add( Create( function, function.Identifier, Function, $"{function.ReturnType} {function.Identifier}{function.ParameterList}", isMember ) );
				break;

			case GlobalStatementSyntax { Statement: LocalDeclarationStatementSyntax local }:
				foreach ( var variable in local.Declaration.Variables )
				{
					into.Add( Create( variable, variable.Identifier, local.IsConst ? Constant : Variable, local.Declaration.Type.ToString(), isMember ) );
				}
				break;

			case BaseTypeDeclarationSyntax type:
			{
				var kind = type switch
				{
					EnumDeclarationSyntax => Enum,
					StructDeclarationSyntax => Struct,
					InterfaceDeclarationSyntax => Interface,
					_ => Class
				};
				var declaration = Create( type, type.Identifier, kind, type.BaseList?.ToString() ?? "", isMember );
				into.Add( declaration );
				if ( type is TypeDeclarationSyntax container )
				{
					foreach ( var member in container.Members ) Add( member, declaration.Children, true );
				}
				else if ( type is EnumDeclarationSyntax enumeration )
				{
					foreach ( var member in enumeration.Members )
					{
						declaration.Children.Add( Create( member, member.Identifier, EnumMember, "", true ) );
					}
				}
				break;
			}

			case MethodDeclarationSyntax method:
				into.Add( Create( method, method.Identifier, isMember ? Method : Function, $"{method.ReturnType} {method.Identifier}{method.ParameterList}", isMember ) );
				break;

			case ConstructorDeclarationSyntax constructor:
				into.Add( Create( constructor, constructor.Identifier, Constructor, $"{constructor.Identifier}{constructor.ParameterList}", isMember ) );
				break;

			case PropertyDeclarationSyntax property:
				into.Add( Create( property, property.Identifier, Property, property.Type.ToString(), isMember ) );
				break;

			case FieldDeclarationSyntax field:
				foreach ( var variable in field.Declaration.Variables )
				{
					var isConst = field.Modifiers.Any( SyntaxKind.ConstKeyword );
					into.Add( Create( variable, variable.Identifier, isConst ? Constant : isMember ? Field : Variable, field.Declaration.Type.ToString(), isMember ) );
				}
				break;
		}
	}

	private static Declaration Create( SyntaxNode node, SyntaxToken name, int kind, string detail, bool isMember )
	{
		// A missing identifier still needs a selection range inside the declaration.
		var nameSpan = name.IsMissing || name.Span.IsEmpty ? new Microsoft.CodeAnalysis.Text.TextSpan( node.SpanStart, 0 ) : name.Span;
		var label = name.IsMissing || string.IsNullOrEmpty( name.ValueText ) ? "?" : name.ValueText;
		return new Declaration( label, kind, detail, node.SpanStart, node.Span.Length, nameSpan.Start, nameSpan.Length, isMember );
	}

	/// <summary>Every declaration in the tree, parents before children.</summary>
	public static IEnumerable<Declaration> Flatten( IEnumerable<Declaration> declarations )
	{
		foreach ( var declaration in declarations )
		{
			yield return declaration;
			foreach ( var child in Flatten( declaration.Children ) ) yield return child;
		}
	}
}
