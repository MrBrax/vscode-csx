/// <summary>A type that only the parent package has.</summary>
public class ParentWeapon
{
	public int Ammo { get; set; }
	public virtual void Fire() { }
}
