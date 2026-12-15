using System.Collections.Concurrent;
using System.Reflection;

namespace Artmann.Ioc;

// The [Inject] members of each type, found by reflection once and shared by every container.
internal static class InjectMembers
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly ConcurrentDictionary<Type, Member[]> Cache = new();

    // Fields before properties; each from the class itself up to its bases, each level's own in declaration order.
    // The order members are filled in is the order the services they need are built in, so it decides the Init order.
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
                    fields.Add(FieldMember(type, field));
                }
            }

            foreach (var property in level.GetProperties(Flags))
            {
                if (property.IsDefined(typeof(InjectAttribute)) && seen.Add(PropertyKey(property)))
                {
                    properties.Add(PropertyMember(type, property));
                }
            }
        }

        return [.. fields, .. properties];
    }

    private static Member FieldMember(Type type, FieldInfo field)
    {
        return new Member(type, field.Name, field.FieldType, true, field.SetValue);
    }

    // A property without a setter can't be filled: it says so instead of a reflection error.
    private static Member PropertyMember(Type type, PropertyInfo property)
    {
        // An override without a setter still has the one its base declares, reached through the virtual call.
        var setter = SetterOf(property);
        Action<object, object?> set = setter == null
            ? (_, _) => throw new InvalidOperationException(NoSetterMessage(type, property.Name))
            : (instance, value) => setter!.Invoke(instance, BindingFlags.DoNotWrapExceptions, null, [value], null);
        return new Member(type, property.Name, property.PropertyType, setter != null, set);
    }

    private static (Type?, string) PropertyKey(PropertyInfo property)
    {
        return ((property.GetMethod ?? property.SetMethod)!.GetBaseDefinition().DeclaringType, property.Name);
    }

    private static MethodInfo? SetterOf(PropertyInfo property)
    {
        for (var level = property.DeclaringType; level != null; level = level.BaseType)
        {
            var setter = level.GetProperty(property.Name, Flags)?.SetMethod;
            if (setter != null)
            {
                return setter;
            }
        }

        return null;
    }

    private static string NoSetterMessage(Type owner, string name)
    {
        return $"{owner.Name}.{name} is [Inject] but has no setter, so it can't be filled.";
    }

    // Owner is the type the members were found for.
    public sealed record Member(Type Owner, string Name, Type Type, bool CanSet, Action<object, object?> Set)
    {
        public string NoSetter => NoSetterMessage(Owner, Name);
    }
}
