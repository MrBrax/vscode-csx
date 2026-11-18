using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SboxCsx;

/// <summary>Language Server Protocol framing over a pair of streams.</summary>
internal sealed class JsonRpc( Stream input, Stream output )
{
	private readonly object _writeLock = new();

	/// <summary>Blocks for the next message. Returns null when the client closes the stream.</summary>
	public JsonObject? Read()
	{
		var length = -1;
		var line = new StringBuilder();
		while ( true )
		{
			var value = input.ReadByte();
			if ( value < 0 ) return null;
			if ( value == '\r' ) continue;
			if ( value != '\n' )
			{
				line.Append( (char)value );
				continue;
			}

			if ( line.Length == 0 )
			{
				if ( length >= 0 ) break;
				continue;
			}

			var header = line.ToString();
			line.Clear();
			var separator = header.IndexOf( ':' );
			if ( separator > 0 && header[..separator].Trim().Equals( "Content-Length", StringComparison.OrdinalIgnoreCase ) )
			{
				length = int.Parse( header[(separator + 1)..].Trim() );
			}
		}

		var body = new byte[length];
		input.ReadExactly( body );
		return JsonNode.Parse( body ) as JsonObject;
	}

	public void Write( JsonObject message )
	{
		message["jsonrpc"] = "2.0";
		var body = JsonSerializer.SerializeToUtf8Bytes( message );
		var header = Encoding.ASCII.GetBytes( $"Content-Length: {body.Length}\r\n\r\n" );
		lock ( _writeLock )
		{
			output.Write( header );
			output.Write( body );
			output.Flush();
		}
	}

	public void Respond( JsonNode? id, JsonNode? result ) => Write( new JsonObject { ["id"] = id?.DeepClone(), ["result"] = result } );

	public void RespondError( JsonNode? id, int code, string message ) => Write( new JsonObject
	{
		["id"] = id?.DeepClone(),
		["error"] = new JsonObject { ["code"] = code, ["message"] = message }
	} );

	public void Notify( string method, JsonNode? parameters ) => Write( new JsonObject { ["method"] = method, ["params"] = parameters } );
}

/// <summary>Converts between UTF-16 offsets (which Breen uses) and protocol line/character positions.</summary>
internal sealed class LineIndex
{
	private readonly List<int> _starts = [0];
	private readonly int _length;

	public LineIndex( string text )
	{
		_length = text.Length;
		for ( var i = 0; i < text.Length; i++ )
		{
			if ( text[i] == '\r' )
			{
				if ( i + 1 < text.Length && text[i + 1] == '\n' ) i++;
				_starts.Add( i + 1 );
			}
			else if ( text[i] == '\n' )
			{
				_starts.Add( i + 1 );
			}
		}
	}

	public JsonObject Position( int offset )
	{
		offset = Math.Clamp( offset, 0, _length );
		var line = _starts.BinarySearch( offset );
		if ( line < 0 ) line = ~line - 1;
		return new JsonObject { ["line"] = line, ["character"] = offset - _starts[line] };
	}

	public JsonObject Range( int start, int length ) => new()
	{
		["start"] = Position( start ),
		["end"] = Position( start + length )
	};

	public int Offset( JsonNode? position )
	{
		var line = Math.Clamp( position?["line"]?.GetValue<int>() ?? 0, 0, _starts.Count - 1 );
		var character = Math.Max( 0, position?["character"]?.GetValue<int>() ?? 0 );
		var end = line + 1 < _starts.Count ? _starts[line + 1] : _length;
		return Math.Min( _starts[line] + character, end );
	}
}
