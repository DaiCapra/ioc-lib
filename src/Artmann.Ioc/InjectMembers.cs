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
        var found = new List<Member>();
        var seen = new HashSet<(Type?, string)>();
        for (var level = type; level != null; level = level.BaseType)
        {
            foreach (var field in level.GetFields(Flags))
            {
                if (field.IsDefined(typeof(InjectAttribute)) && seen.Add((field.DeclaringType, field.Name)))
                {
                    found.Add(new Member(field.Name, field.FieldType, true, field.SetValue));
                }
            }
        }

        for (var level = type; level != null; level = level.BaseType)
        {
            foreach (var property in level.GetProperties(Flags))
            {
                if (property.IsDefined(typeof(InjectAttribute)) && seen.Add((property.DeclaringType, property.Name)))
                {
                    // A property without a setter can't be filled: it says so instead of a reflection error.
                    var name = property.Name;
                    found.Add(property.CanWrite
                        ? new Member(name, property.PropertyType, true, property.SetValue)
                        : new Member(name, property.PropertyType, false, (_, _) => throw new InvalidOperationException(
                            $"{type.Name}.{name} is [Inject] but has no setter, so it can't be filled.")));
                }
            }
        }

        return found.ToArray();
    }

    public sealed record Member(string Name, Type Type, bool CanSet, Action<object, object?> Set);
}
