namespace Maho.Resolution;

internal abstract class ResolutionPass
{
    /// <summary>
    /// Executes this resolution pass against the shared <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    public abstract void Resolve(ResolutionContext context);
}
