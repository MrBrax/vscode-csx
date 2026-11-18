/// <summary>
/// Rotates a sign around its vertical axis.
/// </summary>
public class SpinningSign : Component
{
    /// <summary>
    /// Rotation speed in degrees per second.
    /// </summary>
    [Property]
    public float Speed { get; set; } = 45.0f;

    /// <summary>
    /// Applies the rotation each frame.
    /// </summary>
    protected override void OnUpdate()
    {
        WorldRotation *= Rotation.FromYaw( Speed * Time.Delta );
    }
}
