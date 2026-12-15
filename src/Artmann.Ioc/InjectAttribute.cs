namespace Artmann.Ioc;

// A field or property the container fills, with a private one of a base class included.
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class InjectAttribute : Attribute
{
}
