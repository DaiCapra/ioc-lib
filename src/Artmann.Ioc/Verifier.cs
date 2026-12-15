using static Artmann.Ioc.Resolver;

namespace Artmann.Ioc;

// Walks what a container's registrations need, by type and without making anything: constructor parameters,
// [Inject] members and decorators, from every registration in order. What a factory lambda fetches, and what Init
// fetches with GetInstance, it can't see.
// With a parent: what the parent registers is satisfied there and not walked (the parent verifies its own).
internal sealed class Verifier(Container container)
{
    private readonly List<string> problems = [];
    // Types walked so far, and the ones on the current path, for cycles.
    private readonly HashSet<Type> done = [];
    private readonly List<Type> path = [];
    private readonly HashSet<string> cycles = [];
    // For each unregistered class, the holders that get a copy of it, in the order they were found.
    private readonly Dictionary<Type, List<string>> copies = [];

    public List<string> Run()
    {
        foreach (var service in container.DecoratedTypes())
        {
            if (container.Find(service) == null && container.ParentProvides(service))
            {
                problems.Add($"{service.Name} is registered in the parent, and decorators apply to the container's own "
                    + $"registrations: register {service.Name} in the child to decorate it.");
            }
        }

        CheckParents();
        foreach (var registration in container.GetCurrentRegistrations())
        {
            Walk(registration.ServiceType);
        }

        foreach (var (type, holders) in copies)
        {
            if (typeof(IDependency).IsAssignableFrom(type) && holders.Count > 1)
            {
                problems.Add($"{type.Name} is not registered, so {holders.Count} holders ({string.Join(", ", holders)}) each get a "
                    + "copy, and no copy gets Init. Register it, or RegisterTransient it if copies are meant.");
            }

            if (typeof(IDisposable).IsAssignableFrom(type))
            {
                problems.Add($"{type.Name} is IDisposable but not registered, so {string.Join(", ", holders)} get copies nobody "
                    + "disposes. Register it, or RegisterTransient it if the holders dispose their own.");
            }
        }

        return problems;
    }

    // A parent's service is built by the parent, so it can't take what only the child registers.
    private void CheckParents()
    {
        for (var up = container.Parent; up != null; up = up.Parent)
        {
            var parentVerifier = new Verifier((Container)up);
            foreach (var registration in up.GetCurrentRegistrations())
            {
                foreach (var (needed, _) in parentVerifier.Needs(registration.ServiceType))
                {
                    if (up.Find(needed) == null && !up.ParentProvides(needed) && !Container.IsServiceList(needed)
                        && container.Find(needed) != null)
                    {
                        var name = registration.ServiceType.Name;
                        problems.Add($"{name} (in the parent) needs {needed.Name}, which only the child registers: "
                            + $"the parent's {name} can't take it.");
                    }
                }
            }
        }
    }

    private void Walk(Type type)
    {
        var start = path.IndexOf(type);
        if (start >= 0)
        {
            var chain = path.Skip(start).Append(type).Select(t => t.Name);
            var text = "Dependency cycle: " + string.Join(" -> ", chain);
            if (cycles.Add(text))
            {
                problems.Add(text);
            }

            return;
        }

        if (!done.Add(type))
        {
            return;
        }

        path.Add(type);
        foreach (var (needed, holder) in Needs(type))
        {
            if (container.Find(needed) == null)
            {
                if (container.ParentProvides(needed))
                {
                    continue;
                }

                // An injected list is no dependency: it builds nothing and has nothing to walk.
                if (Container.IsServiceList(needed))
                {
                    continue;
                }

                if (!IsConcrete(needed))
                {
                    problems.Add($"{holder} needs {needed.Name}, which is not registered.");
                    continue;
                }

                if (!copies.TryGetValue(needed, out var holders))
                {
                    copies[needed] = holders = [];
                }

                holders.Add(holder);
            }

            Walk(needed);
        }

        path.RemoveAt(path.Count - 1);
    }

    // What a type needs, each with where it is needed. A type that can't be made says why instead.
    private IEnumerable<(Type Needed, string Holder)> Needs(Type type)
    {
        var registration = container.Find(type);
        var source = registration?.Source;
        var made = source switch
        {
            { Kind: Kind.Construct or Kind.Transient } => source.Implementation!,
            { Kind: Kind.Instance } => source.Instance!.GetType(),
            // A factory's object gets its members filled; what it needs to be made is out of sight.
            { Kind: Kind.Factory } => IsConcrete(type) ? type : null,
            _ => type,
        };

        if (made == null)
        {
            return [];
        }

        var needs = source?.Kind == Kind.Instance || source?.Kind == Kind.Factory
            ? Members(made)
            : Made(made, null);
        if (registration == null || source?.Kind == Kind.Transient)
        {
            return needs;
        }

        return container.DecoratorsOf(type).Aggregate(needs, (all, decorator) => all.Concat(Made(decorator, type)));
    }

    // What making a class takes: its constructor's parameters, a decorated one aside, then its members.
    private IEnumerable<(Type, string)> Made(Type type, Type? decorated)
    {
        var parameters = ParametersOf(type, out var error);
        if (error != null)
        {
            problems.Add(error);
            return [];
        }

        return parameters.Where(parameter => parameter != decorated)
            .Select(parameter => (parameter, $"{type.Name}'s constructor"))
            .Concat(Members(type));
    }

    // A member of the class's own type stays empty (Container.Fill), so it needs nothing.
    private static IEnumerable<(Type, string)> Members(Type type)
    {
        return InjectMembers.Of(type)
            .Where(member => member.Type != type)
            .Select(member => (member.Type, $"{type.Name}.{member.Name}"));
    }
}
