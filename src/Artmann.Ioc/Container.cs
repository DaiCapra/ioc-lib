using System.Collections;
using System.Runtime.ExceptionServices;

namespace Artmann.Ioc;

// A resolver that fills [Inject] members and installs its services: an installer subclasses it, registers in Setup,
// and Install resolves every registration, then runs Init and Setup on the IDependency ones.
// With a parent container, Install, InitOrder and GetCurrentRegistrations cover only its own registrations; the
// parent installs its own. Its lists (GetInstancesOf, an injected IReadOnlyList<T>) hold the parent's services first,
// then its own, leaving out a parent's service type it registers itself.
public class Container : Resolver
{
    // The object being created with given objects on this thread: its inject step takes them. Only that instance
    // sees them, so a service made while filling it doesn't.
    [ThreadStatic] private static Pending? pending;

    private readonly List<IDependency> initOrder = [];
    // The services whose Init and whose Setup ran, so an install retried after one threw runs neither twice.
    private readonly HashSet<IDependency> inited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IDependency> setUp = new(ReferenceEqualityComparer.Instance);
    // Setup runs once. If it threw, its registrations are only partly made, so the failure is kept and every later
    // Install, InstallSteps or Verify throws it again instead of installing with some registrations missing.
    private bool registered;
    private ExceptionDispatchInfo? setupFailure;
    // The injected lists, one per element type. Guarded by its own lock.
    private readonly Dictionary<Type, IServiceList> lists = [];
    // Set when the install first fills the lists: from then on a new list is filled when it is made.
    private volatile bool listsFilled;
    // The children, whose lists hold this container's services too: a wave here refills theirs. Its own lock.
    private readonly List<WeakReference<Container>> children = [];

    public Container()
    {
    }

    // An installer subclass passes its parent through its own constructor.
    public Container(Container? parent) : base(parent)
    {
        parent?.AddChild(this);
    }

    public bool IsInstalled { get; private set; }

    // The services in the order their Init ran during the install.
    public IReadOnlyList<IDependency> InitOrder => initOrder;

    // Every registered service that is a T, each once, built if it wasn't. An IReadOnlyList<T> member or constructor
    // parameter gets the same, as one shared list the install keeps filled (see TryUnregistered).
    public List<T> GetInstancesOf<T>()
    {
        return Services([]).OfType<T>().ToList();
    }

    // Fills the [Inject] members of an object made by hand.
    public void Inject(object? instance)
    {
        if (instance != null)
        {
            InjectAttributes(instance);
        }
    }

    // As Inject; a member that one of the given objects fits takes that object: for what the container doesn't
    // hold, such as the one who made the object.
    public void Inject(object? instance, params object[] given)
    {
        if (instance != null)
        {
            Fill(instance, given, null);
        }
    }

    // The initializer an installer registers for every object (RegisterInitializer<object>(InjectAttributes)), so
    // that what the container makes gets its members filled.
    public void InjectAttributes(object instance)
    {
        if (pending is { } current && ReferenceEquals(current.Instance, instance) && current.Owner == this)
        {
            Fill(instance, current.Given, current.Used);
            return;
        }

        Fill(instance, null, null);
    }

    public void Install()
    {
        foreach (var _ in InstallSteps())
        {
        }
    }

    // Installs a service at a time: each step resolves, inits or sets up one, so a caller can spread an install over
    // frames. Resolving a registration the first time costs the container far more than the service's constructor.
    public IEnumerable InstallSteps()
    {
        if (IsInstalled)
        {
            yield break;
        }

        Register();
        foreach (var step in InitializeSteps())
        {
            yield return step;
        }

        Installed();
        IsInstalled = true;
    }

    // Checks what the registrations need, without making anything or running Init, and throws once listing every
    // problem: a dependency nothing registers, a cycle, a class without exactly one public constructor, an
    // unregistered IDependency given to more than one holder (each gets a copy, none gets Init: a forgotten
    // registration; RegisterTransient says copies are meant) and an unregistered IDisposable (its copies are never
    // disposed). It reads constructors, [Inject] members and decorators: what a factory lambda or an Init fetches
    // it can't see. Runs Setup first if the install hasn't, so a test can call it on a fresh installer.
    public void Verify()
    {
        Register();
        var problems = new Verifier(this).Run();
        if (problems.Count > 0)
        {
            throw new VerifyException(problems);
        }
    }

    // Runs Init and Setup on an object made after the install.
    public void Initialize(IDependency instance)
    {
        instance.Init();
        instance.Setup();
    }

    // Where an installer registers its services.
    protected virtual void Setup()
    {
    }

    // Called once, when every service is resolved, inited and set up; services registered while the install ran
    // included.
    protected virtual void Installed()
    {
    }

    // The initializers run as usual; the inject one takes the given objects for this object.
    protected override void InitializeCreated(object instance, object[] given, bool[] used)
    {
        var previous = pending;
        pending = new Pending(this, instance, given, used);
        try
        {
            base.InitializeCreated(instance, given, used);
        }
        finally
        {
            pending = previous;
        }
    }

    // An IReadOnlyList<T> nothing registered: the container's list of every service that is a T. It is no dependency
    // (asking builds nothing, so it can't make a cycle or change the build order). The install fills it at the start
    // of each wave, before Init, and so does a wave of a parent's install; a list first asked for once the install
    // has filled the lists is filled when it is made. A registration made outside an install isn't listed until the
    // next wave.
    protected override bool TryUnregistered(Type type, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? instance)
    {
        if (!IsServiceList(type))
        {
            instance = null;
            return false;
        }

        instance = ListOf(type);
        return true;
    }

    internal static bool IsServiceList(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>);
    }

    // Filled before it is published, so a list is never seen empty by a later ask. Filling builds nothing, so it
    // can't throw and can't make a cycle with the service that asked for it.
    private IServiceList ListOf(Type type)
    {
        lock (lists)
        {
            if (lists.TryGetValue(type, out var existing))
            {
                return existing;
            }

            var list = (IServiceList)Activator.CreateInstance(typeof(ServiceList<>).MakeGenericType(type.GetGenericArguments()[0]))!;
            if (listsFilled)
            {
                list.Fill(Services([], build: false));
            }

            lists[type] = list;
            return list;
        }
    }

    // The listed services, each once: the parent's first, then this container's own. With build, one that isn't
    // built yet is built; without, it is left out (a list made on the way must not build what asked for it).
    // A type a container below registers is skipped here, so the override stands in for it.
    private object[] Services(HashSet<Type> overridden, bool build = true)
    {
        var all = new List<object>();
        if (Parent is Container up)
        {
            var below = new HashSet<Type>(overridden);
            below.UnionWith(RegisteredTypes());
            all.AddRange(up.Services(below, build));
        }

        all.AddRange(GetCurrentRegistrations()
            .Where(registration => !overridden.Contains(registration.ServiceType))
            .Select(registration => build ? GetInstance(registration.ServiceType) : BuiltInstance(registration.ServiceType))
            .OfType<object>());
        return [.. all.Distinct(ReferenceEqualityComparer.Instance)];
    }

    // Called by this container's own install, which marks its lists as filled.
    private void RefillLists(bool own = true)
    {
        if (own)
        {
            listsFilled = true;
        }

        IServiceList[] all;
        lock (lists)
        {
            all = [.. lists.Values];
        }

        if (listsFilled && !IsDisposing && all.Length > 0)
        {
            var services = Services([]);
            foreach (var list in all)
            {
                list.Fill(services);
            }
        }

        // A child that has filled its lists holds this container's services too. One that hasn't is left alone:
        // filling would build its services before its own install. Its own children are reached either way.
        foreach (var child in Children())
        {
            child.RefillLists(own: false);
        }
    }

    private void AddChild(Container child)
    {
        lock (children)
        {
            children.Add(new WeakReference<Container>(child));
        }
    }

    private List<Container> Children()
    {
        lock (children)
        {
            var alive = new List<Container>();
            children.RemoveAll(reference =>
            {
                if (!reference.TryGetTarget(out var child))
                {
                    return true;
                }

                alive.Add(child);
                return false;
            });
            return alive;
        }
    }

    // The parent's registrations first, so a child of a parent that isn't installed yet still finds them.
    private void Register()
    {
        if (Parent is Container up)
        {
            up.Register();
        }

        if (!registered)
        {
            registered = true;
            RunSetup();
        }

        setupFailure?.Throw();
    }

    private void RunSetup()
    {
        try
        {
            Setup();
        }
        catch (Exception exception)
        {
            setupFailure = ExceptionDispatchInfo.Capture(exception);
        }
    }

    private void Fill(object instance, object[]? given, bool[]? used)
    {
        var type = instance.GetType();
        foreach (var member in InjectMembers.Of(type))
        {
            // A member of the class's own type would resolve back into its own creation, a cycle. It happens when a
            // base class injects a service that itself derives from that base: the member stays empty.
            if (member.Type == type)
            {
                continue;
            }

            member.Set(instance, TakeGiven(member.Type, given, used) ?? GetInstance(member.Type));
        }
    }

    // Resolving a service (and running its Init) can register more: an Init that calls RegisterSingleton. A wave
    // repeats while the last one added registrations, so late ones get their Init and Setup too. Classes made for
    // each holder on the way are not listed, so they don't add a wave.
    // Within a wave, Init and Setup follow dependencies: a service comes after the ones it needs, because that is
    // the order they finished building in. Registration order only decides between services that don't depend on
    // each other.
    private IEnumerable InitializeSteps()
    {
        int registrationCount;
        do
        {
            registrationCount = GetCurrentRegistrations().Length;

            // A service registered twice is one instance, seen once. A service set up already, in an earlier wave or
            // an install that threw, isn't in the wave.
            var wave = new List<IDependency>();
            var seen = new HashSet<IDependency>(ReferenceEqualityComparer.Instance);
            foreach (var registration in GetCurrentRegistrations())
            {
                AddWaveDependencies(registration.ServiceType, wave, seen);
                yield return null;
            }

            // Before any Init, so Init and Setup see every service of the wave in a list.
            RefillLists();
            wave = wave.OrderBy(BuildPosition).ToList();
            foreach (var dependency in wave.Where(dependency => !inited.Contains(dependency)))
            {
                dependency.Init();
                initOrder.Add(dependency);
                inited.Add(dependency);
                yield return null;
            }

            foreach (var dependency in wave)
            {
                dependency.Setup();
                setUp.Add(dependency);
                yield return null;
            }
        } while (GetCurrentRegistrations().Length != registrationCount);
    }

    // A decorated service is a chain: the inner one and any decorator that is a dependency each count.
    private void AddWaveDependencies(Type serviceType, List<IDependency> wave, HashSet<IDependency> seen)
    {
        var instance = GetInstance(serviceType);
        var chain = BuiltChain(serviceType);
        foreach (var dependency in (chain.Length > 0 ? chain : [instance]).OfType<IDependency>())
        {
            if (!setUp.Contains(dependency) && seen.Add(dependency))
            {
                wave.Add(dependency);
            }
        }
    }

    private interface IServiceList
    {
        void Fill(IEnumerable<object> services);
    }

    // Replaced whole on each fill, so a thread reading it while it is refilled sees the old or the new contents.
    private sealed class ServiceList<T> : IReadOnlyList<T>, IServiceList
    {
        private volatile T[] items = [];

        public int Count => items.Length;

        public T this[int index] => items[index];

        public void Fill(IEnumerable<object> services)
        {
            items = services.OfType<T>().ToArray();
        }

        public IEnumerator<T> GetEnumerator()
        {
            return ((IEnumerable<T>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    private sealed record Pending(Container Owner, object Instance, object[] Given, bool[] Used);
}
