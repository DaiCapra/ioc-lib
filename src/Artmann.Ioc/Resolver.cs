using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Artmann.Ioc;

// A reflection container: lazy singletons, classes made new for each holder, decorators and initializers.
// A class with other than one public constructor fails when first resolved, not when registered.
// Safe to use from several threads: each singleton is built under its own lock, and nothing else is locked while
// constructors and initializers run. A cycle split across threads (each singleton waiting for the other one's lock)
// deadlocks instead of throwing; a cycle on one thread throws.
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

    // Whoever answers for the types this resolver doesn't register itself; null for a root.
    private readonly Resolver? parent;

    private readonly ConcurrentDictionary<Type, Registration> registrations = new();
    // Registration order, for GetCurrentRegistrations. Changed only under registrationLock, which also guards adding
    // to registrations, decorators and initializers.
    private readonly List<Registration> order = [];
    private readonly Lock registrationLock = new();
    private readonly ConcurrentDictionary<Type, Type[]> decorators = new();
    private volatile Action<object>[] initializers = [];
    // Singletons the initializers ran on, so an alias (a Func<T> returning one) doesn't initialize it again.
    // Copies per holder aren't kept: nothing else holds them. Its own lock.
    private readonly HashSet<object> initialized = new(ReferenceEqualityComparer.Instance);
    // IDisposable singletons this resolver made, in the order they were made. Its own lock.
    private readonly List<object> created = [];
    // Where each singleton finished building. A service finishes after what it needs, so this is a dependency
    // order. An alias shares its instance's place. Its own lock.
    private readonly Dictionary<object, int> built = new(ReferenceEqualityComparer.Instance);
    // Set when Dispose starts: from then on nothing new is made.
    private volatile bool disposing;
    // Set when Dispose has finished: from then on every GetInstance throws.
    private volatile bool disposed;

    public Resolver()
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
        lock (existing.Gate)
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
        lock (registration.Gate)
        {
            ThrowIfBuilt(registration, "decorated");
            AddDecorator(service, typeof(TDecorator));
        }
    }

    // Runs on every object the resolver makes, and on a registered instance when it is first resolved.
    public void RegisterInitializer<T>(Action<T> initializer) where T : class
    {
        ArgumentNullException.ThrowIfNull(initializer);
        // By T, not by the delegate's own type: an Action<object> passed for a narrower T must still only see Ts.
        Action<object> wrapped = typeof(T) == typeof(object)
            ? (Action<object>)(object)initializer
            : instance =>
            {
                if (instance is T typed)
                {
                    initializer(typed);
                }
            };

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
    protected virtual bool TryUnregistered(Type type, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? instance)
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

    // The first given object that fits the type, marked in used; null when none fits or nothing is given.
    internal static object? TakeGiven(Type type, object[]? given, bool[]? used)
    {
        if (given == null)
        {
            return null;
        }

        var index = Array.FindIndex(given, type.IsInstanceOfType);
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
        if (given == null)
        {
            var instance = CreateObject(type, null, null, null, null);
            RunInitializers(instance);
            return instance;
        }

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
        var skip = new HashSet<object>(ReferenceEqualityComparer.Instance) { this };
        foreach (var registration in GetCurrentRegistrations())
        {
            if (registration.Source is { Kind: Kind.Instance, Instance: { } instance })
            {
                skip.Add(instance);
            }
        }

        // An object tracked twice (a Func<T> alias returns one built already) keeps its first place.
        var unique = owned.Where(skip.Add).ToList();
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
        lock (existing.Gate)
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
    // The same goes for a class made for each holder that was handed out: each holder has its own.
    private static void ThrowIfBuilt(Registration registration, string change)
    {
        if (registration.Instance != null || registration.HandedOut)
        {
            throw new InvalidOperationException($"{registration.ServiceType.Name} can't be {change}: it has already been created.");
        }
    }

    private object Resolve(Type type, Registration? registration)
    {
        ObjectDisposedException.ThrowIf(disposing, this);
        // Not registered here (a copy made earlier doesn't count): a parent that registers it builds and owns it.
        if (parent != null && registration is not { Explicit: true } && ParentProvides(type))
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
            // A class made for each holder: new each time, its decorators too when it was registered as one. A
            // decorated class nobody registered is built once, as the decorated service.
            if (registration.Source.Kind == Kind.Transient && (registration.Intended || !decorators.ContainsKey(type)))
            {
                return ResolveTransient(type, registration);
            }

            return Build(registration);
        }
        catch when (added)
        {
            Forget(registration);
            throw;
        }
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
        var instance = CreateObject(registration.Source.Implementation!, null, null, null, null);
        RunInitializers(instance);
        instance = Decorate(type, instance, RunInitializers);
        registration.HandedOut = true;
        return instance;
    }

    // A class that couldn't be created the first time leaves no entry behind, so a later resolve starts clean.
    private void Forget(Registration registration)
    {
        lock (registrationLock)
        {
            if (registration is { Listed: false, Intended: false, Instance: null, HandedOut: false, Source.Kind: Kind.Transient }
                && registrations.TryGetValue(registration.ServiceType, out var current) && current == registration)
            {
                registrations.TryRemove(registration.ServiceType, out _);
            }
        }
    }

    private object Build(Registration registration)
    {
        lock (registration.Gate)
        {
            if (registration.Instance is { } existing)
            {
                return existing;
            }

            // Read under the lock: an override may have landed since the caller looked.
            var instance = CreateFrom(registration.ServiceType, registration.Source);
            instance = Decorate(registration.ServiceType, instance, FinishSingleton);

            lock (built)
            {
                built.TryAdd(instance, built.Count);
            }

            registration.Instance = instance;
            return instance;
        }
    }

    // Wraps the instance in the service's decorators, first registered innermost; initialize runs on each wrapper.
    private object Decorate(Type service, object instance, Action<object> initialize)
    {
        foreach (var decorator in DecoratorsOf(service))
        {
            instance = CreateObject(decorator, service, instance, null, null);
            initialize(instance);
        }

        return instance;
    }

    // A singleton is initialized once and disposed with the resolver.
    private void FinishSingleton(object instance)
    {
        InitializeOnce(instance);
        Track(instance);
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
                var made = source.Factory!() ?? throw new InvalidOperationException($"The factory for {service.Name} returned null.");
                // A parent's singleton was initialized there, and the parent disposes it.
                if (ParentBuilt(made))
                {
                    return made;
                }

                // An alias returns a singleton this resolver built already: InitializeOnce skips it.
                InitializeOnce(made);
                Track(made);
                return made;
            default:
                var instance = CreateObject(source.Implementation!, null, null, null, null);
                FinishSingleton(instance);
                return instance;
        }
    }

    private Registration AutoRegister(Type type, out bool added)
    {
        added = false;
        if (!IsConcrete(type))
        {
            throw new InvalidOperationException(
                $"{type.Name} is not registered, and only a concrete class can be created without a registration.");
        }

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

    // For singletons only: runs once per singleton, never when a built one is read.
    private void InitializeOnce(object instance)
    {
        lock (initialized)
        {
            if (!initialized.Add(instance))
            {
                return;
            }
        }

        try
        {
            RunInitializers(instance);
        }
        catch
        {
            // Not built, so the next resolve initializes it again.
            lock (initialized)
            {
                initialized.Remove(instance);
            }

            throw;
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
        // singleton built already (a Func<T> alias returns one) is in that list, so it isn't disposed twice.
        if (BuildPosition(instance) == int.MaxValue)
        {
            disposable.Dispose();
        }

        throw new ObjectDisposedException(GetType().Name);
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

        var parameters = constructors[0].GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        return new Plan(constructors[0], parameters, null);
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
        // True once a class made for each holder has been made for someone.
        internal volatile bool HandedOut;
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

    private readonly record struct Frame(Resolver Owner, Type Type);

    // Pops the frame Enter pushed.
    private readonly struct Scope(List<Frame> stack) : IDisposable
    {
        public void Dispose()
        {
            stack.RemoveAt(stack.Count - 1);
        }
    }
}
