using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Artmann.Ioc;

// A reflection container: lazy singletons, classes made new for each holder, decorators and initializers.
// A class with other than one public constructor fails when first resolved, not when registered.
// Safe to use from several threads: each singleton is built under its own lock, and nothing else is locked while
// constructors and initializers run. A cycle on one thread throws; a cycle across threads (each waiting for a lock or
// an initializer run the other holds) throws on the thread that closes it.
// Lock order: a registration's Gate, then registrationLock. Never take a Gate while holding registrationLock.
// A resolver can have a parent. A type the parent registers (and this one doesn't) comes from the parent: the parent
// builds it with its own registrations, initializers and decorators, and owns and disposes it. This one makes and
// disposes only its own.
public class Resolver : IDisposable
{
    // How to construct each type, found by reflection once and shared by every resolver.
    private static readonly ConcurrentDictionary<Type, Plan> Plans = new();

    // The services each thread is building, so a cycle throws instead of overflowing the stack.
    [ThreadStatic] private static List<Frame>? building;

    // Who waits for what across threads, so a loop of waits throws instead of hanging. Waits are by thread id; what is
    // awaited is a Registration (its Gate) or an InitRun. A leaf lock: nothing else is taken or called while held.
    private static readonly Lock graph = new();
    private static readonly Dictionary<int, object> waits = [];

    // Whoever answers for the types this resolver doesn't register itself; null for a root.
    private readonly Resolver? parent;

    private readonly ConcurrentDictionary<Type, Registration> registrations = new();
    // Registration order, for GetCurrentRegistrations. Changed only under registrationLock, which also guards adding
    // to registrations, decorators and initializers.
    private readonly List<Registration> order = [];
    private readonly Lock registrationLock = new();
    private readonly ConcurrentDictionary<Type, Type[]> decorators = new();
    private volatile Action<object>[] initializers = [];
    // Singletons the initializers ran or are running on, so an alias (a Func<T> returning one) doesn't initialize it
    // again, and waits for the first run to finish. Copies per holder aren't kept: nothing else holds them. Its own
    // lock, never held while initializers run.
    private readonly Dictionary<object, InitRun> initialized = new(ReferenceEqualityComparer.Instance);
    // IDisposable singletons this resolver made, in the order they were made. Its own lock.
    private readonly List<object> created = [];
    // Where each singleton finished building. A service finishes after what it needs, so this is a dependency
    // order. An alias shares its instance's place. Its own lock.
    private readonly Dictionary<object, int> built = new(ReferenceEqualityComparer.Instance);
    // Set when Dispose starts: from then on nothing new is made.
    private volatile bool disposing;
    // Set when Dispose has finished: from then on every GetInstance throws.
    private volatile bool disposed;

    public Resolver() : this(null)
    {
    }

    public Resolver(Resolver? parent)
    {
        this.parent = parent;
    }

    public void RegisterSingleton<T>() where T : class
    {
        Register(typeof(T), new Source(Kind.Construct, typeof(T)));
    }

    public void RegisterSingleton<TService, TImplementation>() where TService : class where TImplementation : class, TService
    {
        Register(typeof(TService), new Source(Kind.Construct, typeof(TImplementation)));
    }

    // The resolver owns what the factory returns and disposes it once, also when it is an alias of a singleton built
    // here. An object a parent built (the factory got it from the parent) stays the parent's.
    public void RegisterSingleton<T>(Func<T> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        Register(typeof(T), new Source(Kind.Factory, Factory: factory));
    }

    public void RegisterSingleton(Type serviceType, Type implementationType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        ArgumentNullException.ThrowIfNull(implementationType);
        if (!serviceType.IsAssignableFrom(implementationType))
        {
            throw new ArgumentException($"{implementationType.Name} is not a {serviceType.Name}.", nameof(implementationType));
        }

        Register(serviceType, new Source(Kind.Construct, implementationType));
    }

    // The caller keeps owning the object: the resolver never disposes it.
    public void RegisterInstance<T>(T instance) where T : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        Register(typeof(T), new Source(Kind.Instance, Instance: instance));
    }

    // A class meant to be a new object for each holder. An unregistered class is one too; this says it is on purpose.
    // It is not listed: nothing installs it.
    public void RegisterTransient<T>() where T : class
    {
        var type = typeof(T);
        if (!IsConcrete(type))
        {
            throw new ArgumentException($"{type.Name} is not a concrete class, so it can't be made for each holder.");
        }

        Registration? existing;
        lock (registrationLock)
        {
            if (!registrations.TryGetValue(type, out existing))
            {
                registrations[type] = new Registration(type, new Source(Kind.Transient, type)) { Intended = true };
                return;
            }
        }

        // Under the build lock, so a decorated class can't finish building as a singleton while it changes.
        using (Hold(existing))
        {
            lock (registrationLock)
            {
                if (existing.Listed)
                {
                    throw new InvalidOperationException($"{type.Name} is registered as a singleton already.");
                }

                // Built once already (a decorated class nobody registered): everyone holds that one object.
                if (existing.Instance != null)
                {
                    throw new InvalidOperationException($"{type.Name} can't be made for each holder: it has already been created.");
                }

                existing.Intended = true;
            }
        }
    }

    // Decorators wrap their service whether registered before or after it, and survive an override.
    // A second decorator for the same service wraps the first.
    public void RegisterDecorator<TService, TDecorator>() where TService : class where TDecorator : class, TService
    {
        var service = typeof(TService);
        Registration? registration;
        lock (registrationLock)
        {
            // Without a registration nothing can be building the service, and a later auto-registration takes
            // registrationLock too, so it sees this decorator.
            if (!registrations.TryGetValue(service, out registration))
            {
                AddDecorator(service, typeof(TDecorator));
                return;
            }
        }

        // Under the service's build lock, so it can't be built halfway through. The lock is taken after
        // registrationLock is let go: a build holds its Gate and may then take registrationLock.
        using (Hold(registration))
        {
            ThrowIfBuilt(registration, "decorated");
            AddDecorator(service, typeof(TDecorator));
        }
    }

    // Runs on every object the resolver makes, and on a registered instance when it is first resolved.
    public void RegisterInitializer<T>(Action<T> initializer) where T : class
    {
        ArgumentNullException.ThrowIfNull(initializer);
        var wrapped = WrapInitializer(initializer);
        lock (registrationLock)
        {
            initializers = [.. initializers, wrapped];
        }
    }

    // The registrations made explicitly, in the order they were first made.
    public Registration[] GetCurrentRegistrations()
    {
        lock (registrationLock)
        {
            return order.ToArray();
        }
    }

    // Builds an object with its constructor and initializers, and neither registers nor keeps it: the caller owns it.
    public object Create(Type type)
    {
        return CreateChecked(type, null);
    }

    public T Create<T>() where T : class
    {
        return (T)Create(typeof(T));
    }

    // As Create, with given objects for this one object: a constructor parameter that one of them fits takes it,
    // and so does an [Inject] member where the resolver fills them. Services made on the way don't see them.
    // A given object nothing takes is a mistake.
    public object Create(Type type, params object[] given)
    {
        return CreateChecked(type, given);
    }

    public T Create<T>(params object[] given) where T : class
    {
        return (T)Create(typeof(T), given);
    }

    public T GetInstance<T>() where T : class
    {
        return (T)GetInstance(typeof(T));
    }

    public object GetInstance(Type type)
    {
        // A built singleton: one lookup and one volatile read, no lock.
        if (registrations.TryGetValue(type, out var registration) && registration.Instance is { } instance && !disposed)
        {
            return instance;
        }

        return Resolve(type, registration);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    // Disposes the IDisposable singletons this resolver made, newest first, each once. They are tracked as they
    // finish building, so a service is disposed before what it depends on.
    // RegisterInstance objects are left alone: one of them is usually the resolver itself.
    // While it runs, a Dispose method can still get a singleton that exists, but nothing new is made.
    // Afterwards GetInstance throws, also for a singleton that exists.
    protected virtual void Dispose(bool disposeManaged)
    {
        if (!disposeManaged)
        {
            return;
        }

        object[] owned;
        lock (created)
        {
            if (disposing)
            {
                return;
            }

            disposing = true;
            owned = created.ToArray();
            created.Clear();
        }

        try
        {
            DisposeOwned(owned);
        }
        finally
        {
            disposed = true;
        }
    }

    // Runs the initializers on an object made with given objects. A resolver that fills members from the given
    // objects overrides it, marks in used what it took, and still runs every initializer once.
    protected virtual void InitializeCreated(object instance, object[] given, bool[] used)
    {
        RunInitializers(instance);
    }

    // A hook for a subclass to answer a type nothing registers, before the resolver would create it as a class.
    protected virtual bool TryUnregistered(Type type, [NotNullWhen(true)] out object? instance)
    {
        instance = null;
        return false;
    }

    // Where a singleton finished building, or int.MaxValue if it hasn't (or isn't one).
    internal int BuildPosition(object instance)
    {
        lock (built)
        {
            return built.TryGetValue(instance, out var position) ? position : int.MaxValue;
        }
    }

    // For Verify: the registration of a type, if it has one; registered explicitly or with RegisterTransient.
    internal Registration? Find(Type type)
    {
        return registrations.TryGetValue(type, out var registration) && registration.Explicit
            ? registration
            : null;
    }

    internal Resolver? Parent => parent;

    internal bool IsDisposing => disposing;

    // True when a parent, or its parent, built the object as one of its singletons.
    private bool ParentBuilt(object instance)
    {
        return Ancestors().Any(up => up.BuildPosition(instance) != int.MaxValue);
    }

    // True when a parent, or its parent, registers the type: this resolver would take it from there.
    internal bool ParentProvides(Type type)
    {
        return Ancestors().Any(up => up.Find(type) != null);
    }

    // The types this resolver registers itself (explicitly or with RegisterTransient).
    internal Type[] RegisteredTypes()
    {
        return [.. registrations.Values.Where(registration => registration.Explicit).Select(registration => registration.ServiceType)];
    }

    // The services this resolver has decorators for.
    internal Type[] DecoratedTypes()
    {
        return [.. decorators.Keys];
    }

    internal Type[] DecoratorsOf(Type service)
    {
        return decorators.GetValueOrDefault(service, []);
    }

    // The constructor parameters of a type, or why it can't be made.
    internal static Type[] ParametersOf(Type type, out string? error)
    {
        var plan = PlanOf(type);
        error = plan.Error;
        return plan.Parameters;
    }

    // The first given object that fits the type and isn't used yet, else the first that fits, marked in used; null when
    // none fits or nothing is given. So two given objects of one type fill two parameters of that type.
    internal static object? TakeGiven(Type type, object[]? given, bool[]? used)
    {
        if (given == null)
        {
            return null;
        }

        var index = -1;
        for (var i = 0; used != null && i < given.Length && index < 0; i++)
        {
            if (!used[i] && type.IsInstanceOfType(given[i]))
            {
                index = i;
            }
        }

        if (index < 0)
        {
            index = Array.FindIndex(given, type.IsInstanceOfType);
        }

        if (index < 0)
        {
            return null;
        }

        if (used != null)
        {
            used[index] = true;
        }

        return given[index];
    }

    // The singleton this resolver's own registration of the type has built already, or null: building nothing.
    internal object? BuiltInstance(Type type)
    {
        return Find(type)?.Instance;
    }

    // The objects this resolver's own registration of the type built, innermost first and the service itself last;
    // empty until it is built. A decorated service is more than one.
    internal object[] BuiltChain(Type type)
    {
        return Find(type) is { Instance: not null } registration ? registration.Chain : [];
    }

    // The parent, its parent and so on.
    internal IEnumerable<Resolver> Ancestors()
    {
        for (var up = parent; up != null; up = up.parent)
        {
            yield return up;
        }
    }

    // Why a decorator of a type the parent registers doesn't apply; Resolve throws it and Verify reports it.
    internal static string DecoratedInParent(Type type)
    {
        return $"{type.Name} is registered in the parent, and decorators apply to the container's own registrations: "
            + $"register {type.Name} here to decorate it.";
    }

    private object CreateChecked(Type type, object[]? given)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (given is { Length: 0 })
        {
            given = null;
        }

        foreach (var candidate in given ?? [])
        {
            ArgumentNullException.ThrowIfNull(candidate, nameof(given));
        }

        ObjectDisposedException.ThrowIf(disposing, this);
        using var scope = Enter(type);
        return given == null ? CreateWithoutGiven(type) : CreateWithGiven(type, given);
    }

    private object CreateWithoutGiven(Type type)
    {
        var instance = CreateObject(type, null, null, null, null);
        RunInitializers(instance);
        return instance;
    }

    private object CreateWithGiven(Type type, object[] given)
    {
        var used = new bool[given.Length];
        var made = CreateObject(type, null, null, given, used);
        InitializeCreated(made, given, used);
        var unused = Array.IndexOf(used, false);
        if (unused >= 0)
        {
            throw new InvalidOperationException(
                $"{type.Name} takes no {given[unused].GetType().Name}: no constructor parameter or [Inject] member fits it.");
        }

        return made;
    }

    private void DisposeOwned(object[] owned)
    {
        // An object tracked twice (a Func<T> alias returns one built already) keeps its first place.
        var seen = NotOwned();
        var unique = owned.Where(seen.Add).ToList();
        List<Exception>? errors = null;
        for (var i = unique.Count - 1; i >= 0; i--)
        {
            // One failing Dispose must not leave the rest (and their threads) running.
            try
            {
                ((IDisposable)unique[i]).Dispose();
            }
            catch (Exception e)
            {
                (errors ??= []).Add(e);
            }
        }

        if (errors is [var only])
        {
            ExceptionDispatchInfo.Throw(only);
        }

        if (errors != null)
        {
            throw new AggregateException(errors);
        }
    }

    // The resolver itself and the registered instances stay their owner's: never disposed here.
    private HashSet<object> NotOwned()
    {
        var skip = new HashSet<object>(ReferenceEqualityComparer.Instance) { this };
        foreach (var registration in GetCurrentRegistrations())
        {
            if (registration.Source is { Kind: Kind.Instance, Instance: { } instance })
            {
                skip.Add(instance);
            }
        }

        return skip;
    }

    private void Register(Type service, Source source)
    {
        Registration? existing;
        lock (registrationLock)
        {
            if (!registrations.TryGetValue(service, out existing))
            {
                var registration = new Registration(service, source) { Listed = true };
                registrations[service] = registration;
                order.Add(registration);
                return;
            }
        }

        // An override keeps the registration's place in the order; only how it is built changes.
        using (Hold(existing))
        {
            ThrowIfBuilt(existing, "replaced");
            existing.Source = source;
        }

        // A class resolved without a registration was not listed; an explicit registration lists it.
        lock (registrationLock)
        {
            if (!existing.Listed)
            {
                existing.Listed = true;
                existing.Intended = false;
                order.Add(existing);
            }
        }
    }

    // Called with registrationLock held or taken here (the lock can be taken twice by one thread).
    private void AddDecorator(Type service, Type decorator)
    {
        lock (registrationLock)
        {
            decorators[service] = [.. decorators.GetValueOrDefault(service, []), decorator];
        }
    }

    // Whoever resolved the service already would keep the old object, so the change would only half apply.
    // The same goes for a class made for each holder that was handed out or is being made: each holder has its own.
    private static void ThrowIfBuilt(Registration registration, string change)
    {
        if (registration.Instance != null || registration.HandedOut || registration.Making > 0)
        {
            throw new InvalidOperationException($"{registration.ServiceType.Name} can't be {change}: it has already been created.");
        }
    }

    private object Resolve(Type type, Registration? registration)
    {
        ObjectDisposedException.ThrowIf(disposing, this);
        if (IsFromParent(type, registration))
        {
            return ResolveFromParent(type);
        }

        if (registration == null && TryUnregistered(type, out var special))
        {
            return special;
        }

        var added = false;
        registration ??= AutoRegister(type, out added);
        try
        {
            using var scope = Enter(type);
            return IsMadeForEachHolder(type, registration)
                ? ResolveTransient(type, registration)
                : Build(registration);
        }
        catch when (added)
        {
            Forget(registration);
            throw;
        }
    }

    // Not registered here (a copy made earlier doesn't count): a parent that registers it builds and owns it.
    private bool IsFromParent(Type type, Registration? registration)
    {
        return parent != null && registration is not { Explicit: true } && ParentProvides(type);
    }

    // A class made for each holder: new each time, its decorators too when it was registered as one. A decorated
    // class nobody registered is built once, as the decorated service.
    private bool IsMadeForEachHolder(Type type, Registration registration)
    {
        return registration.Source.Kind == Kind.Transient && (registration.Intended || !decorators.ContainsKey(type));
    }

    private object ResolveFromParent(Type type)
    {
        if (decorators.ContainsKey(type))
        {
            throw new InvalidOperationException(DecoratedInParent(type));
        }

        return parent!.GetInstance(type);
    }

    private object ResolveTransient(Type type, Registration registration)
    {
        // Counted as being made before building, with the decorators it will get: a decorator registered meanwhile is
        // refused, not lost. Under the Gate, which RegisterDecorator holds when it checks.
        Type[] chain;
        using (Hold(registration))
        {
            registration.Making++;
            chain = DecoratorsOf(type);
        }

        var made = false;
        try
        {
            var instance = CreateObject(registration.Source.Implementation!, null, null, null, null);
            RunInitializers(instance);
            var decorated = Decorate(chain, type, instance, RunInitializers);
            made = true;
            return decorated;
        }
        finally
        {
            // Only a build that finished counts as handed out, so a failed first resolve still leaves no entry (see
            // Forget), and one failing build can't undo another's.
            using (Hold(registration))
            {
                registration.Making--;
                if (made)
                {
                    registration.HandedOut = true;
                }
            }
        }
    }

    // A class that couldn't be created the first time leaves no entry behind, so a later resolve starts clean.
    private void Forget(Registration registration)
    {
        lock (registrationLock)
        {
            if (registration is { Listed: false, Intended: false, Instance: null, HandedOut: false, Making: 0, Source.Kind: Kind.Transient }
                && registrations.TryGetValue(registration.ServiceType, out var current) && current == registration)
            {
                registrations.TryRemove(registration.ServiceType, out _);
            }
        }
    }

    private object Build(Registration registration)
    {
        using (Hold(registration))
        {
            if (registration.Instance is { } existing)
            {
                return existing;
            }

            // Read under the lock: an override may have landed since the caller looked.
            var inner = CreateFrom(registration.ServiceType, registration.Source);
            var chain = new List<object> { inner };
            var instance = Decorate(DecoratorsOf(registration.ServiceType), registration.ServiceType, inner, wrapper =>
            {
                FinishSingleton(wrapper);
                chain.Add(wrapper);
            });

            // Every object of the chain is a singleton built here, the inner one first.
            lock (built)
            {
                foreach (var made in chain)
                {
                    built.TryAdd(made, built.Count);
                }
            }

            registration.Chain = [.. chain];
            registration.Instance = instance;
            return instance;
        }
    }

    // Wraps the instance in the service's decorators, first registered innermost; initialize runs on each wrapper.
    private object Decorate(Type[] chain, Type service, object instance, Action<object> initialize)
    {
        foreach (var decorator in chain)
        {
            instance = CreateObject(decorator, service, instance, null, null);
            initialize(instance);
        }

        return instance;
    }

    // A singleton is initialized once and disposed with the resolver. Tracked first, so one whose initializers throw
    // is still disposed with the resolver.
    private void FinishSingleton(object instance)
    {
        Track(instance);
        InitializeOnce(instance);
    }

    private object CreateFrom(Type service, Source source)
    {
        switch (source.Kind)
        {
            case Kind.Instance:
                // Initialized at its first resolve, not when registered.
                InitializeOnce(source.Instance!);
                return source.Instance!;
            case Kind.Factory:
                return CreateFromFactory(service, source.Factory!);
            default:
                var instance = CreateObject(source.Implementation!, null, null, null, null);
                FinishSingleton(instance);
                return instance;
        }
    }

    private object CreateFromFactory(Type service, Func<object> factory)
    {
        var made = factory() ?? throw new InvalidOperationException($"The factory for {service.Name} returned null.");
        // A parent's singleton was initialized there, and the parent disposes it.
        if (ParentBuilt(made))
        {
            return made;
        }

        // An alias returns a singleton this resolver built already: InitializeOnce skips it.
        FinishSingleton(made);
        return made;
    }

    private Registration AutoRegister(Type type, out bool added)
    {
        added = false;
        if (!IsConcrete(type))
        {
            throw new InvalidOperationException(
                $"{type.Name} is not registered, and only a concrete class can be created without a registration.");
        }

        // Throws why the type can't be made, before anything is registered.
        GetPlan(type);

        lock (registrationLock)
        {
            if (registrations.TryGetValue(type, out var existing))
            {
                return existing;
            }

            // Looked up and marked handed out, but not listed: it is no registration anyone asked for.
            var registration = new Registration(type, new Source(Kind.Transient, type));
            registrations[type] = registration;
            added = true;
            return registration;
        }
    }

    // The one place objects are made: the one public constructor. A parameter of the decorated type takes inner, one a
    // given object fits takes that (marked in used), and any other one GetInstance.
    private object CreateObject(Type type, Type? decorated, object? inner, object[]? given, bool[]? used)
    {
        var plan = GetPlan(type);
        var arguments = new object?[plan.Parameters.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var parameter = plan.Parameters[i];
            arguments[i] = parameter == decorated ? inner : TakeGiven(parameter, given, used) ?? GetInstance(parameter);
        }

        return plan.Constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, arguments, null);
    }

    private void RunInitializers(object instance)
    {
        foreach (var initializer in initializers)
        {
            initializer(instance);
        }
    }

    // For singletons only: runs once per singleton, never when a built one is read. A caller that finds another
    // thread running them waits for it, and sees its exception; the thread running them passes (an initializer that
    // resolves an alias of the same object).
    private void InitializeOnce(object instance)
    {
        var mine = new InitRun(Environment.CurrentManagedThreadId, instance.GetType());
        InitRun? other;
        lock (initialized)
        {
            if (!initialized.TryGetValue(instance, out other))
            {
                initialized[instance] = mine;
            }
        }

        if (other != null)
        {
            AwaitInitRun(other);
            return;
        }

        try
        {
            RunInitializers(instance);
        }
        catch (Exception e)
        {
            // Not built, so the next resolve initializes it again.
            mine.Failure = e;
            lock (initialized)
            {
                initialized.Remove(instance);
            }

            throw;
        }
        finally
        {
            mine.Done.Set();
        }
    }

    // Waits for another thread's run of the initializers, then rethrows its failure. This thread's own run passes.
    private static void AwaitInitRun(InitRun other)
    {
        if (other.Thread == Environment.CurrentManagedThreadId)
        {
            return;
        }

        if (!other.Done.IsSet)
        {
            BlockOn(other, () => other.Done.Wait());
        }

        if (other.Failure != null)
        {
            ExceptionDispatchInfo.Throw(other.Failure);
        }
    }

    private void Track(object instance)
    {
        if (instance is not IDisposable disposable)
        {
            return;
        }

        lock (created)
        {
            if (!disposing)
            {
                created.Add(instance);
                return;
            }
        }

        // Dispose already took its list, so nothing would dispose this one: do it here, and fail the build. A
        // singleton built already (a Func<T> alias returns one) is in that list, so it isn't disposed twice, and what
        // DisposeOwned leaves alone stays alone.
        if (BuildPosition(instance) == int.MaxValue && !NotOwned().Contains(instance))
        {
            disposable.Dispose();
        }

        throw new ObjectDisposedException(GetType().Name);
    }

    // Takes the registration's Gate until the scope is disposed. A thread that owns it already takes it again (the
    // Gate is re-entrant). A wait that would close a loop across threads throws instead of blocking.
    private static GateScope Hold(Registration registration)
    {
        var me = Environment.CurrentManagedThreadId;
        if (!registration.Gate.TryEnter())
        {
            BlockOn(registration, () => registration.Gate.Enter());
        }

        lock (graph)
        {
            registration.GateOwner = me;
            registration.GateDepth++;
        }

        return new GateScope(registration);
    }

    // Clears the owner on the outermost release, before the Gate goes.
    private static void Release(Registration registration)
    {
        lock (graph)
        {
            if (--registration.GateDepth == 0)
            {
                registration.GateOwner = 0;
            }
        }

        registration.Gate.Exit();
    }

    // Runs a blocking wait with awaited recorded as what this thread waits for, so a loop of waits throws (see BeginWait).
    private static void BlockOn(object awaited, Action wait)
    {
        BeginWait(awaited);
        try
        {
            wait();
        }
        finally
        {
            EndWait();
        }
    }

    // Records that this thread is about to wait for the Gate or run, and throws if the owners' waits lead back here.
    private static void BeginWait(object awaited)
    {
        var me = Environment.CurrentManagedThreadId;
        string? cycle;
        lock (graph)
        {
            cycle = FindCycle(me, awaited);
            if (cycle == null)
            {
                waits[me] = awaited;
            }
        }

        if (cycle != null)
        {
            throw new InvalidOperationException($"Dependency cycle across threads: {cycle}");
        }
    }

    private static void EndWait()
    {
        lock (graph)
        {
            waits.Remove(Environment.CurrentManagedThreadId);
        }
    }

    // Follows owner, then what the owner waits for, and so on; the loop if it comes back to this thread. Under graph.
    private static string? FindCycle(int me, object awaited)
    {
        var names = new List<string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var node = awaited;
        while (seen.Add(node))
        {
            names.Add(NameOf(node));
            var owner = OwnerOf(node);
            if (owner == me)
            {
                names.Add(names[0]);
                return string.Join(" -> ", names);
            }

            if (owner == 0 || !waits.TryGetValue(owner, out var next))
            {
                return null;
            }

            node = next;
        }

        return null;
    }

    private static string NameOf(object node)
    {
        return node is Registration registration ? registration.ServiceType.Name : ((InitRun)node).Type.Name;
    }

    // The thread holding a registration's Gate, or the thread running an initializer run that isn't done; 0 for neither.
    private static int OwnerOf(object node)
    {
        return node switch
        {
            Registration held => held.GateOwner,
            InitRun run when !run.Done.IsSet => run.Thread,
            _ => 0,
        };
    }

    // Marks the type as being built on this thread until the scope is disposed.
    private Scope Enter(Type type)
    {
        var stack = building ??= [];
        var start = stack.FindIndex(frame => frame.Owner == this && frame.Type == type);
        if (start >= 0)
        {
            throw new InvalidOperationException(DescribeCycle(stack, start, type));
        }

        stack.Add(new Frame(this, type));
        return new Scope(stack);
    }

    private string DescribeCycle(List<Frame> stack, int start, Type type)
    {
        var text = new StringBuilder("Dependency cycle: ");
        foreach (var frame in stack.Skip(start).Where(frame => frame.Owner == this))
        {
            text.Append(frame.Type.Name).Append(" -> ");
        }

        return text.Append(type.Name).ToString();
    }

    private static Plan PlanOf(Type type)
    {
        return Plans.GetOrAdd(type, static t => MakePlan(t));
    }

    // The plan of a type that can be made; throws why not.
    private static Plan GetPlan(Type type)
    {
        var plan = PlanOf(type);
        return plan.Error == null ? plan : throw new InvalidOperationException(plan.Error);
    }

    private static Plan MakePlan(Type type)
    {
        if (!IsConcrete(type))
        {
            return Plan.Failed($"{type.Name} is not a concrete class, so it can't be created.");
        }

        var constructors = type.GetConstructors();
        if (constructors.Length != 1)
        {
            return Plan.Failed($"{type.Name} has {constructors.Length} public constructors; it needs exactly one to be created.");
        }

        var constructor = constructors[0];
        var parameters = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        return new Plan(constructor, parameters, null);
    }

    private static Action<object> WrapInitializer<T>(Action<T> initializer) where T : class
    {
        // By T, not by the delegate's own type: an Action<object> passed for a narrower T must still only see Ts.
        return typeof(T) == typeof(object)
            ? (Action<object>)(object)initializer
            : instance =>
            {
                if (instance is T typed)
                {
                    initializer(typed);
                }
            };
    }

    // A class the container may make up on its own. Not object, a string, an array or a delegate: a parameter of
    // such a type is never a service, and a made-up one would stay in the registrations.
    internal static bool IsConcrete(Type type)
    {
        return type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters
            && type != typeof(object) && type != typeof(string) && !type.IsArray
            && !typeof(Delegate).IsAssignableFrom(type);
    }

    public sealed class Registration
    {
        // Held while the singleton is built, and by overrides and decorators so they can't race the build.
        internal readonly Lock Gate = new();
        internal volatile Source Source;
        // The built singleton; null until then, and always for a class made for each holder.
        internal volatile object? Instance;
        // The built singleton and what it decorates, innermost first, Instance last; set just before Instance.
        internal volatile object[] Chain = [];
        // True once a class made for each holder has been made for someone.
        internal volatile bool HandedOut;
        // How many of it are being made now. Changed under the Gate.
        internal volatile int Making;
        // The thread that holds the Gate and how many times it took it; 0 when free. Changed under graph.
        internal int GateOwner;
        internal int GateDepth;
        // True when it is in the registration order: registered explicitly. Changed under registrationLock.
        internal bool Listed;
        // True for RegisterTransient: made for each holder on purpose. Changed under registrationLock.
        internal bool Intended;

        // Registered on purpose, by RegisterSingleton and the like or by RegisterTransient.
        internal bool Explicit => Listed || Intended;

        internal Registration(Type serviceType, Source source)
        {
            ServiceType = serviceType;
            Source = source;
        }

        public Type ServiceType { get; }
    }

    internal enum Kind
    {
        Construct,
        Transient,
        Factory,
        Instance,
    }

    // How a registration makes its object. Immutable, so an override swaps it in one write.
    internal sealed record Source(Kind Kind, Type? Implementation = null, Func<object>? Factory = null, object? Instance = null);

    private sealed record Plan(ConstructorInfo Constructor, Type[] Parameters, string? Error)
    {
        public static Plan Failed(string error)
        {
            return new Plan(null!, [], error);
        }
    }

    // One run of the initializers on an object: who runs it, when it is done and how it failed.
    private sealed class InitRun(int thread, Type type)
    {
        public int Thread { get; } = thread;
        public Type Type { get; } = type;
        public ManualResetEventSlim Done { get; } = new();
        public volatile Exception? Failure;
    }

    private readonly struct GateScope(Registration registration) : IDisposable
    {
        public void Dispose()
        {
            Release(registration);
        }
    }

    private readonly record struct Frame(Resolver Owner, Type Type);

    private readonly struct Scope(List<Frame> stack) : IDisposable
    {
        public void Dispose()
        {
            stack.RemoveAt(stack.Count - 1);
        }
    }
}
