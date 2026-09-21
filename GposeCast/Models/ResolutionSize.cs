namespace GposeCast.Models;

/// <summary>
/// Immutable render-resolution value used by the GPose screenshot resolution workflow.
/// </summary>
public readonly record struct ResolutionSize(int Width, int Height)
{
    /// <summary>Returns true when both dimensions are usable positive values.</summary>
    public bool IsValid => Width > 0 && Height > 0;

    /// <inheritdoc />
    public override string ToString() => $"{Width} × {Height}";
}
