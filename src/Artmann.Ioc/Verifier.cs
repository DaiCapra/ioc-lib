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
    // For each unregistered class, the holders that get a copy of it, in the order they were found.
    private readonly Dictionary<Type, List<string>> copies = [];
    // What each type needs, worked out once: a type that can't be made reports why once.
    private readonly Dictionary<Type, List<(Type Needed, string Holder)>> needs = [];

    // How a resolver would satisfy a type something needs.
    private enum How
    {
        // Its own registration (explicit or RegisterTransient).
        Registered,
        // A parent's registration.
        Parent,
        // An injected list: it builds nothing.
        List,
        // An unregistered class, made anew for each holder.
        Copy,
        // An unregistered class with decorators: made once, decorated, whoever asks.
        Single,
        // An interface or abstract class nobody registers.
        Unmakeable,
    }

    private static How HowSatisfied(Resolver resolver, Type type)
    {
        if (resolver.Find(type) != null)
        {
            return How.Registered;
        }

        if (resolver.ParentProvides(type))
        {
            return How.Parent;
        }

        if (Container.IsServiceList(type))
        {
            return How.List;
        }

        if (!IsConcrete(type))
        {
            return How.Unmakeable;
        }

        return resolver.DecoratorsOf(type).Length > 0 ? How.Single : How.Copy;
    }

    // A class made for two services has the same problems twice: each is reported once.
    private void Report(string problem)
    {
        if (!problems.Contains(problem))
        {
            problems.Add(problem);
        }
    }

    public List<string> Run()
    {
        foreach (var service in container.DecoratedTypes())
        {
            if (container.Find(service) == null && container.ParentProvides(service))
            {
                problems.Add(DecoratedInParent(service));
            }
        }

        CheckParents();

        foreach (var registration in container.GetCurrentRegistrations())
        {
            // One reached as a need is already walked, and walking it again would count another holder.
            if (!done.Contains(registration.ServiceType))
            {
                Walk(registration.ServiceType);
            }
        }

        foreach (var (type, holders) in copies)
        {
            ReportCopies(type, holders);
        }

        return problems;
    }

    private void ReportCopies(Type type, List<string> holders)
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

    // A parent's service is built by the parent, so it can't take what only the child registers, however far down
    // through copies of unregistered classes that need is.
    private void CheckParents()
    {
        foreach (var up in container.Ancestors())
        {
            var parentVerifier = new Verifier((Container)up);
            foreach (var registration in up.GetCurrentRegistrations())
            {
                CheckParentService(up, parentVerifier, registration.ServiceType);
            }
        }
    }

    private void CheckParentService(Resolver up, Verifier parentVerifier, Type service)
    {
        var visited = new HashSet<Type> { service };
        var pending = new Stack<Type>([service]);
        while (pending.Count > 0)
        {
            foreach (var (needed, _) in parentVerifier.NeedsOf(pending.Pop()))
            {
                var how = HowSatisfied(up, needed);
                if (how is How.Copy or How.Single or How.Unmakeable && container.Find(needed) != null)
                {
                    problems.Add($"{service.Name} (in the parent) needs {needed.Name}, which only the child registers: "
                        + $"the parent's {service.Name} can't take it.");
                }
                else if (how is How.Copy or How.Single && visited.Add(needed))
                {
                    pending.Push(needed);
                }
            }
        }
    }

    private void Walk(Type type)
    {
        var start = path.IndexOf(type);
        if (start >= 0)
        {
            Report("Dependency cycle: " + string.Join(" -> ", path.Skip(start).Append(type).Select(t => t.Name)));
            return;
        }

        if (!done.Add(type))
        {
            // Each copy of a class makes its own copies of what it needs: count those holders again.
            if (MadePerHolder(type))
            {
                Recount(type, [type]);
            }

            return;
        }

        path.Add(type);
        foreach (var (needed, holder) in NeedsOf(type))
        {
            var how = HowSatisfied(container, needed);
            if (how is How.Parent or How.List)
            {
                continue;
            }

            if (how is How.Unmakeable)
            {
                problems.Add($"{holder} needs {needed.Name}, which is not registered.");
                continue;
            }

            if (how is How.Copy)
            {
                AddCopy(needed, holder);
            }

            Walk(needed);
        }

        path.RemoveAt(path.Count - 1);
    }

    private void AddCopy(Type type, string holder)
    {
        if (!copies.TryGetValue(type, out var holders))
        {
            copies[type] = holders = [];
        }

        holders.Add(holder);
    }

    // True for what is made anew for each holder: an unregistered class, or a RegisterTransient one.
    private bool MadePerHolder(Type type)
    {
        return container.Find(type) is { } registration
            ? registration.Source.Kind == Kind.Transient
            : HowSatisfied(container, type) == How.Copy;
    }

    // Adds a holder for every copy a copy of the type makes, down through copies of copies.
    private void Recount(Type type, HashSet<Type> visiting)
    {
        foreach (var (needed, holder) in NeedsOf(type))
        {
            if (!MadePerHolder(needed))
            {
                continue;
            }

            if (copies.TryGetValue(needed, out var holders))
            {
                holders.Add(holder);
            }

            if (visiting.Add(needed))
            {
                Recount(needed, visiting);
            }
        }
    }

    // What a type needs, each with where it is needed: what is made for it, and then its decorators, which are made
    // for any type that has them. A type that can't be made says why instead.
    private List<(Type Needed, string Holder)> NeedsOf(Type type)
    {
        if (!needs.TryGetValue(type, out var found))
        {
            needs[type] = found = Made(type)
                .Concat(container.DecoratorsOf(type).SelectMany(decorator => Constructed(decorator, type)))
                .ToList();
        }

        return found;
    }

    // What making the type itself takes, by how it is registered.
    private IEnumerable<(Type, string)> Made(Type type)
    {
        var source = container.Find(type)?.Source;
        return source switch
        {
            { Kind: Kind.Construct or Kind.Transient } => Constructed(source.Implementation!, null),
            { Kind: Kind.Instance } => Members(source.Instance!.GetType()),
            // A factory's object gets its members filled; what it needs to be made is out of sight.
            { Kind: Kind.Factory } => IsConcrete(type) ? Members(type) : [],
            _ => Constructed(type, null),
        };
    }

    // What making a class takes: its constructor's parameters, a decorated one aside, then its members.
    private IEnumerable<(Type, string)> Constructed(Type type, Type? decorated)
    {
        var parameters = ParametersOf(type, out var error);
        if (error != null)
        {
            Report(error);
            return [];
        }

        return parameters.Where(parameter => parameter != decorated)
            .Select(parameter => (parameter, $"{type.Name}'s constructor"))
            .Concat(Members(type));
    }

    // A member of the class's own type stays empty (Container.Fill), so it needs nothing.
    private IEnumerable<(Type, string)> Members(Type type)
    {
        foreach (var member in InjectMembers.Of(type).Where(member => member.Type != type))
        {
            if (!member.CanSet)
            {
                Report(member.NoSetter);
                continue;
            }

            yield return (member.Type, $"{type.Name}.{member.Name}");
        }
    }
}
