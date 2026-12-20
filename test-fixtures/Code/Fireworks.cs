/// <summary>
/// A global type that nests a type named Event, as the engine's Component.IPressable does. Scripts must
/// still be able to name IPressable.Event while both are loaded.
/// </summary>
public static class Fireworks
{
	public sealed class Event
	{
		public int Rockets { get; set; }
	}
}
