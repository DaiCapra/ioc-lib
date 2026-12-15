using System.Collections.Concurrent;
using System.Reflection;

namespace Artmann.Ioc;

// The [Inject] members of each type, found by reflection once and shared by every container.
internal static class InjectMembers
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly ConcurrentDictionary<Type, Member[]> Cache = new();

    // Fields before properties; each from the class itself up to its bases, the first time a member shows up. The
    // order members are filled in is the order the services they need are built in, so it decides the Init order.
    public static Member[] Of(Type type)
    {
        return Cache.GetOrAdd(type, static t => Find(t));
    }

    private static Member[] Find(Type type)
    {
        var fields = new List<Member>();
        var properties = new List<Member>();
        // A field is told apart by the class that declares it, so a base's private field of the same name still counts.
        // An override is the same property as the one it overrides, so a property goes by the class that first declares it.
        var seen = new HashSet<object>();
        for (var level = type; level != null; level = level.BaseType)
        {
            foreach (var field in level.GetFields(Flags))
            {
                if (field.IsDefined(typeof(InjectAttribute)) && seen.Add((field.DeclaringType, field.Name)))
                {
                    fields.Add(new Member(type, field.Name, field.FieldType, true, field.SetValue));
                }
            }

            foreach (var property in level.GetProperties(Flags))
            {
                if (property.IsDefined(typeof(InjectAttribute)) && seen.Add(((property.GetMethod ?? property.SetMethod)!.GetBaseDefinition().DeclaringType, property.Name)))
                {
                    // A property without a setter can't be filled: it says so instead of a reflection error.
                    var member = new Member(type, property.Name, property.PropertyType, property.CanWrite, property.SetValue);
                    properties.Add(property.CanWrite
                        ? member
                        : member with { Set = (_, _) => throw new InvalidOperationException(member.NoSetter) });
                }
            }
        }

        return [.. fields, .. properties];
    }

    // Owner is the type the members were found for.
    public sealed record Member(Type Owner, string Name, Type Type, bool CanSet, Action<object, object?> Set)
    {
        public string NoSetter => $"{Owner.Name}.{Name} is [Inject] but has no setter, so it can't be filled.";
    }
}
