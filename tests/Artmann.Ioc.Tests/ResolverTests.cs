using Artmann.Ioc;

namespace Artmann.Ioc.Tests
{
    // What Resolver does beyond ContainerTests: cycle messages, threads, initializing once, and its own errors.
    public class ResolverTests
    {
        private interface IService
        {
            string Name { get; }
        }

        private sealed class ServiceA : IService
        {
            public string Name => "A";
        }

        private sealed class ServiceB : IService
        {
            public string Name => "B";
        }

        private sealed class Wrapper : IService
        {
            public readonly IService Inner;

            public Wrapper(IService inner)
            {
                Inner = inner;
            }

            public string Name => "W(" + Inner.Name + ")";
        }

        private sealed class OuterWrapper : IService
        {
            public readonly IService Inner;

            public OuterWrapper(IService inner)
            {
                Inner = inner;
            }

            public string Name => "O(" + Inner.Name + ")";
        }

        private class Leaf
        {
        }

        private sealed class LeafWrapper : Leaf
        {
            public readonly Leaf Inner;

            public LeafWrapper(Leaf inner)
            {
                Inner = inner;
            }
        }

        private sealed class OtherLeaf
        {
        }

        private sealed class NeedsLeaf
        {
            public readonly Leaf Leaf;

            public NeedsLeaf(Leaf leaf)
            {
                Leaf = leaf;
            }
        }

        private sealed class NoPublicConstructor
        {
            private NoPublicConstructor()
            {
            }
        }

        private sealed class ThrowingParameterless
        {
            public ThrowingParameterless()
            {
                throw new FormatException("parameterless");
            }
        }

        private sealed class ThrowingWithParameter
        {
            public ThrowingWithParameter(Leaf leaf)
            {
                throw new FormatException("with parameter");
            }
        }

        private sealed class NeedsUnregisteredService
        {
            public NeedsUnregisteredService(IService service)
            {
            }
        }

        private sealed class NeedsFactory
        {
            public NeedsFactory(Func<Leaf> make)
            {
            }
        }

        private sealed class ResolvesOnDispose : IDisposable
        {
            private readonly Resolver _owner;

            public Leaf Existing;
            public Exception NewOne;

            public ResolvesOnDispose(Resolver owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                Existing = _owner.GetInstance<Leaf>();
                try
                {
                    _owner.GetInstance<OtherLeaf>();
                }
                catch (Exception e)
                {
                    NewOne = e;
                }
            }
        }

        private sealed class CycleA
        {
            public CycleA(CycleB b)
            {
            }
        }

        private sealed class CycleB
        {
            public CycleB(CycleA a)
            {
            }
        }

        private sealed class SelfCycle
        {
            public SelfCycle(SelfCycle self)
            {
            }
        }

        // Gets its dependency from an initializer, as [Inject] fields do.
        private sealed class InjectedA
        {
            public InjectedB B;
        }

        private sealed class InjectedB
        {
            public InjectedB(InjectedA a)
            {
            }
        }

        private sealed class Log
        {
            private readonly List<string> _entries = new();

            public void Add(string entry)
            {
                lock (_entries)
                {
                    _entries.Add(entry);
                }
            }

            public string[] Entries
            {
                get
                {
                    lock (_entries)
                    {
                        return _entries.ToArray();
                    }
                }
            }
        }

        private sealed class FirstDisposable : IDisposable
        {
            private readonly Log _log;

            public int Disposed;

            public FirstDisposable(Log log)
            {
                _log = log;
            }

            public void Dispose()
            {
                Disposed++;
                _log.Add("dispose FirstDisposable");
            }
        }

        private sealed class FailingDisposable : IDisposable
        {
            public void Dispose()
            {
                throw new FormatException("dispose failed");
            }
        }

        // Holds Blocking's constructor until released.
        private sealed class Gate
        {
            public readonly ManualResetEventSlim Started = new();
            public readonly ManualResetEventSlim Release = new();
        }

        private sealed class Blocking
        {
            public Blocking(Gate gate)
            {
                gate.Started.Set();
                gate.Release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        // In the shape of an installer: registers itself.
        private sealed class OwnResolver : Resolver
        {
            public int DisposeCalls;

            public OwnResolver()
            {
                RegisterInstance(this);
            }

            protected override void Dispose(bool disposing)
            {
                DisposeCalls++;
                base.Dispose(disposing);
            }
        }

        private Resolver _resolver;

        [SetUp]
        public void SetUp()
        {
            _resolver = new Resolver();
        }

        [TearDown]
        public void TearDown()
        {
            _resolver.Dispose();
        }

        private Type[] Registered()
        {
            return _resolver.GetCurrentRegistrations()
                .Select(registration => registration.ServiceType)
                .ToArray();
        }

        private Dictionary<object, int> CountInitializers()
        {
            var calls = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            _resolver.RegisterInitializer<object>(instance =>
            {
                lock (calls)
                {
                    calls[instance] = calls.GetValueOrDefault(instance) + 1;
                }
            });
            return calls;
        }

        // 1. Registrations

        [Test]
        public void Register_By_Type_Rejects_An_Unrelated_Implementation()
        {
            Assert.Throws<ArgumentException>(() => _resolver.RegisterSingleton(typeof(IService), typeof(Leaf)));
        }

        [Test]
        public void Registering_A_Class_Already_Handed_Out_Throws_And_Leaves_It_Unlisted()
        {
            // Whoever got one keeps their own instance, so a singleton now would only half apply.
            var first = _resolver.GetInstance<Leaf>();

            Assert.Throws<InvalidOperationException>(() => _resolver.RegisterSingleton<Leaf>());
            Assert.Throws<InvalidOperationException>(() => _resolver.RegisterInstance(first));
            Assert.Throws<InvalidOperationException>(() => _resolver.RegisterDecorator<Leaf, LeafWrapper>());
            Assert.That(_resolver.GetInstance<Leaf>(), Is.TypeOf<Leaf>().And.Not.SameAs(first));
            Assert.That(Registered(), Does.Not.Contain(typeof(Leaf)));
        }

        [Test]
        public void Unbuilt_Service_Can_Be_Replaced_After_Other_Resolves()
        {
            _resolver.RegisterSingleton<IService, ServiceA>();
            _resolver.GetInstance<Leaf>();

            _resolver.RegisterSingleton<IService, ServiceB>();

            Assert.That(_resolver.GetInstance<IService>().Name, Is.EqualTo("B"));
        }

        [Test]
        public void New_Service_Can_Be_Decorated_After_Resolves()
        {
            _resolver.RegisterSingleton<Leaf>();
            _resolver.GetInstance<Leaf>();

            _resolver.RegisterSingleton<IService, ServiceA>();
            _resolver.RegisterDecorator<IService, OuterWrapper>();

            Assert.That(_resolver.GetInstance<IService>().Name, Is.EqualTo("O(A)"));
        }

        // 2. Constructors

        [Test]
        public void No_Public_Constructor_Throws_And_Is_Not_Registered()
        {
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<NoPublicConstructor>());

            Assert.That(error.Message, Does.Contain(nameof(NoPublicConstructor)));
            Assert.That(Registered(), Does.Not.Contain(typeof(NoPublicConstructor)));
        }

        [Test]
        public void Constructor_Exceptions_Are_Not_Wrapped()
        {
            Assert.Throws<FormatException>(() => _resolver.GetInstance<ThrowingParameterless>());
            Assert.Throws<FormatException>(() => _resolver.GetInstance<ThrowingWithParameter>());
        }

        // 3. Decorators

        [Test]
        public void Second_Decorator_Wraps_The_First()
        {
            _resolver.RegisterSingleton<IService, ServiceA>();
            _resolver.RegisterDecorator<IService, Wrapper>();
            _resolver.RegisterDecorator<IService, OuterWrapper>();

            Assert.That(_resolver.GetInstance<IService>().Name, Is.EqualTo("O(W(A))"));
        }

        [Test]
        public void Decorated_Unregistered_Class_Is_One_Instance()
        {
            _resolver.RegisterDecorator<Leaf, LeafWrapper>();

            var first = _resolver.GetInstance<Leaf>();

            Assert.That(first, Is.TypeOf<LeafWrapper>());
            Assert.That(_resolver.GetInstance<Leaf>(), Is.SameAs(first));
        }

        // 4. Initializing once

        [Test]
        public void Alias_Of_Decorated_Service_Is_Not_Initialized_Again()
        {
            var calls = CountInitializers();
            _resolver.RegisterSingleton<IService, ServiceA>();
            _resolver.RegisterDecorator<IService, Wrapper>();
            _resolver.RegisterSingleton<Wrapper>(() => (Wrapper)_resolver.GetInstance<IService>());

            var alias = _resolver.GetInstance<Wrapper>();

            Assert.That(alias, Is.SameAs(_resolver.GetInstance<IService>()));
            Assert.That(calls.GetValueOrDefault(alias), Is.EqualTo(1));
            Assert.That(calls.GetValueOrDefault(alias.Inner), Is.EqualTo(1));
        }

        [Test]
        public void Instance_Behind_Two_Services_Is_Initialized_Once()
        {
            var calls = CountInitializers();
            var service = new ServiceA();
            _resolver.RegisterInstance<IService>(service);
            _resolver.RegisterInstance(service);

            _resolver.GetInstance<IService>();
            _resolver.GetInstance<ServiceA>();

            Assert.That(calls.GetValueOrDefault(service), Is.EqualTo(1));
        }

        [Test]
        public void Alias_Of_Transient_Is_Initialized_Again()
        {
            // Transients aren't remembered, so a Func that returns one initializes it a second time.
            var calls = CountInitializers();
            _resolver.RegisterSingleton<IService>(() => _resolver.GetInstance<ServiceA>());

            var service = _resolver.GetInstance<IService>();

            Assert.That(calls.GetValueOrDefault(service), Is.EqualTo(2));
        }

        [Test]
        public void Failed_Singleton_Is_Not_Cached()
        {
            var fail = true;
            var seen = new List<ServiceA>();
            _resolver.RegisterInitializer<ServiceA>(service =>
            {
                seen.Add(service);
                if (fail)
                {
                    throw new FormatException();
                }
            });
            _resolver.RegisterSingleton<ServiceA>();

            Assert.Throws<FormatException>(() => _resolver.GetInstance<ServiceA>());
            fail = false;
            var second = _resolver.GetInstance<ServiceA>();

            // A new object, initialized, and that one is kept.
            Assert.That(seen.Count, Is.EqualTo(2));
            Assert.That(second, Is.SameAs(seen[1]).And.Not.SameAs(seen[0]));
            Assert.That(_resolver.GetInstance<ServiceA>(), Is.SameAs(second));
        }

        [Test]
        public void Instance_Whose_Initializer_Failed_Is_Initialized_Again()
        {
            var runs = 0;
            _resolver.RegisterInitializer<ServiceA>(_ =>
            {
                if (++runs == 1)
                {
                    throw new FormatException();
                }
            });
            var service = new ServiceA();
            _resolver.RegisterInstance(service);

            Assert.Throws<FormatException>(() => _resolver.GetInstance<ServiceA>());

            Assert.That(_resolver.GetInstance<ServiceA>(), Is.SameAs(service));
            Assert.That(runs, Is.EqualTo(2));
        }

        // 5. Cycles

        [Test]
        public void Constructor_Cycle_Message_Lists_The_Chain()
        {
            _resolver.RegisterSingleton<CycleA>();
            _resolver.RegisterSingleton<CycleB>();

            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<CycleA>());

            Assert.That(error.Message, Does.Contain("CycleA -> CycleB -> CycleA"));
        }

        [Test]
        public void Transient_Cycle_Throws()
        {
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<CycleB>());
            Assert.That(error.Message, Does.Contain("CycleB -> CycleA -> CycleB"));

            error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<SelfCycle>());
            Assert.That(error.Message, Does.Contain("SelfCycle -> SelfCycle"));
        }

        [Test]
        public void A_Class_That_Could_Not_Be_Created_Leaves_Nothing_Behind()
        {
            // Else a later resolve would find a half-made entry.
            Assert.That(() => _resolver.GetInstance<NeedsUnregisteredService>(), Throws.InvalidOperationException);
            Assert.That(() => _resolver.GetInstance<CycleB>(), Throws.InvalidOperationException);
            Assert.That(() => _resolver.GetInstance<ThrowingParameterless>(), Throws.TypeOf<FormatException>());
            Assert.That(() => _resolver.GetInstance<ThrowingWithParameter>(), Throws.TypeOf<FormatException>());

            Assert.That(Registered(), Is.Empty);

            // The failed classes can still be registered: nothing was handed out for them.
            _resolver.RegisterSingleton<NeedsUnregisteredService>();
            _resolver.RegisterSingleton<ThrowingParameterless>();
            Assert.That(Registered(), Is.EqualTo(new[] { typeof(NeedsUnregisteredService), typeof(ThrowingParameterless) }));
        }

        [Test]
        public void A_Dispose_Method_Can_Get_An_Existing_Singleton_But_Nothing_New()
        {
            var resolver = new Resolver();
            resolver.RegisterInstance(resolver);
            resolver.RegisterSingleton<Leaf>();
            resolver.RegisterSingleton<OtherLeaf>();
            resolver.RegisterSingleton<ResolvesOnDispose>();
            var leaf = resolver.GetInstance<Leaf>();
            var disposable = resolver.GetInstance<ResolvesOnDispose>();

            resolver.Dispose();

            Assert.That(disposable.Existing, Is.SameAs(leaf));
            Assert.That(disposable.NewOne, Is.TypeOf<ObjectDisposedException>());
            Assert.That(() => resolver.GetInstance<Leaf>(), Throws.TypeOf<ObjectDisposedException>());
        }

        [Test]
        public void Object_String_Array_And_Delegate_Are_Never_Made_Up()
        {
            Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance(typeof(object)));
            Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance(typeof(string)));
            Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance(typeof(int[])));
            Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance(typeof(Func<Leaf>)));

            // The error names the parameter's own type, and nothing is left registered.
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<NeedsFactory>());
            Assert.That(error.Message, Does.Contain("Func"));
            Assert.That(Registered(), Is.Empty);
        }

        [Test]
        public void Typed_Initializer_Given_A_Wider_Delegate_Still_Sees_Only_Its_Type()
        {
            var seen = new List<object>();
            Action<object> add = seen.Add;
            _resolver.RegisterInitializer<ServiceA>(add);

            _resolver.GetInstance<Leaf>();
            var service = _resolver.GetInstance<ServiceA>();

            Assert.That(seen, Is.EqualTo(new object[] { service }));
        }

        [Test]
        public void A_Class_Created_Before_Stays_Handed_Out_And_Unlisted_When_A_Later_Creation_Fails()
        {
            var fail = false;
            _resolver.RegisterInitializer<Leaf>(_ =>
            {
                if (fail)
                {
                    throw new FormatException("later");
                }
            });
            _resolver.GetInstance<Leaf>();
            fail = true;

            Assert.That(() => _resolver.GetInstance<Leaf>(), Throws.TypeOf<FormatException>());
            Assert.That(Registered(), Is.Empty);
            Assert.Throws<InvalidOperationException>(() => _resolver.RegisterSingleton<Leaf>());
        }

        [Test]
        public void Initializer_Cycle_Message_Lists_The_Chain()
        {
            _resolver.RegisterInitializer<InjectedA>(a => a.B = _resolver.GetInstance<InjectedB>());
            _resolver.RegisterSingleton<InjectedA>();

            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<InjectedA>());

            Assert.That(error.Message, Does.Contain("InjectedA -> InjectedB -> InjectedA"));
        }

        [Test]
        public void Resolver_Is_Usable_After_A_Cycle()
        {
            Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<CycleA>());

            Assert.That(_resolver.GetInstance<NeedsLeaf>(), Is.Not.Null);
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.GetInstance<CycleA>());
            Assert.That(error.Message, Does.Contain("Dependency cycle: CycleA -> CycleB -> CycleA"));
        }

        [Test]
        public void Another_Resolver_Used_During_A_Resolve_Is_Not_A_Cycle()
        {
            _resolver.RegisterSingleton(() =>
            {
                using var other = new Resolver();
                return other.GetInstance<NeedsLeaf>();
            });

            Assert.That(_resolver.GetInstance<NeedsLeaf>().Leaf, Is.Not.Null);
        }

        // 6. Threads

        [Test]
        public void Concurrent_Resolves_Of_Unregistered_Types_List_Nothing()
        {
            var types = new[] { typeof(Leaf), typeof(OtherLeaf), typeof(NeedsLeaf), typeof(ServiceA), typeof(ServiceB) };

            Parallel.For(0, 64, i =>
            {
                for (var j = 0; j < 100; j++)
                {
                    _resolver.GetInstance(types[(i + j) % types.Length]);
                }
            });

            Assert.That(Registered(), Is.Empty);

            // Each type has one entry, handed out: registering it now throws.
            foreach (var type in types.Where(type => !type.IsInterface))
            {
                Assert.Throws<InvalidOperationException>(() => _resolver.RegisterSingleton(type, type));
            }
        }

        [Test]
        public void Explicit_Registration_Of_An_Unresolved_Class_Is_Listed()
        {
            _resolver.RegisterSingleton<Leaf>();

            Assert.That(Registered(), Is.EqualTo(new[] { typeof(Leaf) }));
        }

        [Test]
        public void A_Class_Only_Resolved_Unregistered_Is_Never_Listed()
        {
            _resolver.GetInstance<Leaf>();
            _resolver.GetInstance<Leaf>();
            _resolver.GetInstance<NeedsLeaf>();

            Assert.That(Registered(), Is.Empty);
        }

        // 6b. Create

        private sealed class NeedsLeafAndInjected
        {
            public readonly Leaf Leaf;
            public bool Initialized;

            public NeedsLeafAndInjected(Leaf leaf)
            {
                Leaf = leaf;
            }
        }

        private sealed class DisposableLeaf : IDisposable
        {
            public int Disposed;

            public void Dispose()
            {
                Disposed++;
            }
        }

        private abstract class AbstractLeaf
        {
        }

        [Test]
        public void Create_Makes_A_New_Object_Each_Call()
        {
            var first = _resolver.Create<Leaf>();
            var second = _resolver.Create<Leaf>();

            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(_resolver.Create(typeof(Leaf)), Is.TypeOf<Leaf>());
        }

        [Test]
        public void Create_Runs_Initializers_On_The_New_Object()
        {
            _resolver.RegisterInitializer<NeedsLeafAndInjected>(made => made.Initialized = true);

            var made = _resolver.Create<NeedsLeafAndInjected>();

            Assert.That(made.Initialized, Is.True);
        }

        [Test]
        public void Create_Resolves_Constructor_Parameters_With_Get_Instance()
        {
            _resolver.RegisterSingleton<Leaf>();

            var made = _resolver.Create<NeedsLeafAndInjected>();

            Assert.That(made.Leaf, Is.SameAs(_resolver.GetInstance<Leaf>()));
        }

        [Test]
        public void Create_Neither_Lists_Nor_Caches_Nor_Hands_Out()
        {
            var made = _resolver.Create<Leaf>();

            Assert.That(Registered(), Is.Empty);
            Assert.That(_resolver.GetInstance<Leaf>(), Is.Not.SameAs(made));

            // Nothing was handed out by Create itself: a class never resolved can still be registered after it.
            var other = _resolver.Create<OtherLeaf>();
            _resolver.RegisterSingleton<OtherLeaf>();

            Assert.That(Registered(), Is.EqualTo(new[] { typeof(OtherLeaf) }));
            Assert.That(_resolver.GetInstance<OtherLeaf>(), Is.Not.SameAs(other));
        }

        [Test]
        public void Create_Does_Not_Dispose_What_It_Made_With_The_Resolver()
        {
            var made = _resolver.Create<DisposableLeaf>();

            _resolver.Dispose();

            Assert.That(made.Disposed, Is.EqualTo(0));
        }

        [Test]
        public void Create_Gives_A_Different_Object_Than_The_Registered_Singleton()
        {
            _resolver.RegisterSingleton<Leaf>();
            var singleton = _resolver.GetInstance<Leaf>();

            var made = _resolver.Create<Leaf>();

            Assert.That(made, Is.Not.SameAs(singleton));
            Assert.That(_resolver.GetInstance<Leaf>(), Is.SameAs(singleton));
        }

        [Test]
        public void Create_Through_A_Cycle_Throws_With_The_Chain()
        {
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.Create<CycleA>());
            Assert.That(error.Message, Does.Contain("CycleA -> CycleB -> CycleA"));

            error = Assert.Throws<InvalidOperationException>(() => _resolver.Create<SelfCycle>());
            Assert.That(error.Message, Does.Contain("SelfCycle -> SelfCycle"));

            // Usable afterwards.
            Assert.That(_resolver.Create<Leaf>(), Is.Not.Null);
        }

        [Test]
        public void Create_Refuses_Types_That_Are_Not_Concrete_Classes()
        {
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(object)));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(string)));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(int[])));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(Func<Leaf>)));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(AbstractLeaf)));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create(typeof(IService)));
            Assert.Throws<InvalidOperationException>(() => _resolver.Create<NoPublicConstructor>());
        }

        [Test]
        public void Create_After_Dispose_Throws_Object_Disposed()
        {
            _resolver.Dispose();

            Assert.Throws<ObjectDisposedException>(() => _resolver.Create<Leaf>());
        }

        [Test]
        public void A_Constructor_Running_Blocks_No_Other_Resolve()
        {
            var gate = new Gate();
            _resolver.RegisterInstance(gate);
            _resolver.RegisterSingleton<Blocking>();
            _resolver.RegisterSingleton<ServiceA>();
            _resolver.GetInstance<ServiceA>();

            var builder = Task.Run(() => _resolver.GetInstance<Blocking>());
            try
            {
                Assert.That(gate.Started.Wait(TimeSpan.FromSeconds(5)), Is.True);

                // Each of these would hang if a lock other than Blocking's own were held across its constructor.
                var other = Task.Run(() =>
                {
                    _resolver.GetInstance<ServiceA>();
                    _resolver.GetInstance<NeedsLeaf>();
                    _resolver.RegisterSingleton<IService, ServiceB>();
                    _resolver.GetInstance<IService>();
                    _resolver.RegisterInitializer<Leaf>(_ => { });
                    return _resolver.GetCurrentRegistrations().Length;
                });

                Assert.That(other.Wait(TimeSpan.FromSeconds(5)), Is.True);
            }
            finally
            {
                gate.Release.Set();
            }

            Assert.That(builder.Wait(TimeSpan.FromSeconds(5)), Is.True);
        }

        // 7. Dispose

        [Test]
        public void Dispose_Continues_Past_A_Failing_Dispose()
        {
            var log = new Log();
            _resolver.RegisterInstance(log);
            _resolver.RegisterSingleton<FirstDisposable>();
            _resolver.RegisterSingleton<FailingDisposable>();
            _resolver.GetInstance<FirstDisposable>();
            _resolver.GetInstance<FailingDisposable>();

            // Newest first: the failing one, then the rest anyway.
            Assert.Throws<FormatException>(() => _resolver.Dispose());
            Assert.That(log.Entries, Is.EqualTo(new[] { "dispose FirstDisposable" }));
        }

        [Test]
        public void Second_Dispose_Does_Nothing()
        {
            _resolver.RegisterInstance(new Log());
            _resolver.RegisterSingleton<FirstDisposable>();
            var first = _resolver.GetInstance<FirstDisposable>();

            _resolver.Dispose();
            _resolver.Dispose();

            Assert.That(first.Disposed, Is.EqualTo(1));
        }

        [Test]
        public void Resolve_After_Dispose_Throws_Object_Disposed()
        {
            _resolver.RegisterSingleton<ServiceA>();
            _resolver.GetInstance<ServiceA>();

            _resolver.Dispose();

            Assert.Throws<ObjectDisposedException>(() => _resolver.GetInstance<ServiceA>());
            Assert.Throws<ObjectDisposedException>(() => _resolver.GetInstance<Leaf>());
        }

        [Test]
        public void Subclass_Registered_As_Itself_Is_Not_Disposed_By_Itself()
        {
            var own = new OwnResolver();
            own.RegisterSingleton<Resolver>(() => own);

            Assert.That(own.GetInstance<OwnResolver>(), Is.SameAs(own));
            Assert.That(own.GetInstance<Resolver>(), Is.SameAs(own));

            own.Dispose();

            Assert.That(own.DisposeCalls, Is.EqualTo(1));
        }

        // 6c. Create with given objects

        private sealed class UsesService
        {
            public readonly IService Service;

            public UsesService(IService service)
            {
                Service = service;
            }
        }

        private sealed class UsesLeafAndDep
        {
            public readonly Leaf Leaf;
            public readonly Dep Dep;

            public UsesLeafAndDep(Leaf leaf, Dep dep)
            {
                Leaf = leaf;
                Dep = dep;
            }
        }

        private sealed class Dep
        {
            public readonly Leaf Leaf;

            public Dep(Leaf leaf)
            {
                Leaf = leaf;
            }
        }

        [Test]
        public void Create_With_A_Given_Object_Fills_The_Constructor_Parameter_It_Fits()
        {
            var leaf = new Leaf();

            var made = _resolver.Create<NeedsLeafAndInjected>(leaf);

            Assert.That(made.Leaf, Is.SameAs(leaf));
            Assert.That(_resolver.Create(typeof(NeedsLeafAndInjected), leaf), Is.TypeOf<NeedsLeafAndInjected>());
        }

        [Test]
        public void Create_With_A_Given_Object_Takes_It_For_An_Interface_Parameter()
        {
            var service = new ServiceA();

            var made = _resolver.Create<UsesService>(service);

            Assert.That(made.Service, Is.SameAs(service));
        }

        [Test]
        public void Create_With_A_Given_Service_Leaves_The_Registered_Singleton_Alone()
        {
            _resolver.RegisterSingleton<IService, ServiceB>();
            var given = new ServiceA();

            var withGiven = _resolver.Create<UsesService>(given);
            var plain = _resolver.Create<UsesService>();

            Assert.That(withGiven.Service, Is.SameAs(given));
            Assert.That(plain.Service, Is.TypeOf<ServiceB>());
            Assert.That(plain.Service, Is.SameAs(_resolver.GetInstance<IService>()));
        }

        [Test]
        public void Create_With_Given_Objects_Does_Not_Leak_Them_Into_Nested_Resolution()
        {
            var leaf = new Leaf();

            var made = _resolver.Create<UsesLeafAndDep>(leaf);

            Assert.That(made.Leaf, Is.SameAs(leaf));
            Assert.That(made.Dep.Leaf, Is.Not.SameAs(leaf));
        }

        [Test]
        public void Create_With_A_Given_Object_Nothing_Takes_Throws_Naming_Both_Types()
        {
            var error = Assert.Throws<InvalidOperationException>(() => _resolver.Create<Leaf>(new ServiceA()));

            Assert.That(error.Message, Does.Contain("Leaf"));
            Assert.That(error.Message, Does.Contain("ServiceA"));
        }

        [Test]
        public void Create_With_A_Null_Given_Object_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => _resolver.Create<Leaf>(new object[] { null }));
        }

        [Test]
        public void Create_With_Given_Objects_Runs_Each_Initializer_Once()
        {
            var runs = 0;
            _resolver.RegisterInitializer<NeedsLeafAndInjected>(_ => runs++);

            _resolver.Create<NeedsLeafAndInjected>(new Leaf());

            Assert.That(runs, Is.EqualTo(1));
        }

        [Test]
        public void Create_With_Given_Objects_Still_Makes_A_New_Object_Per_Call()
        {
            var leaf = new Leaf();

            Assert.That(_resolver.Create<NeedsLeafAndInjected>(leaf), Is.Not.SameAs(_resolver.Create<NeedsLeafAndInjected>(leaf)));
            Assert.That(_resolver.Create<Leaf>(), Is.Not.SameAs(_resolver.Create<Leaf>()));
        }

        private sealed class SlowToBuild : IDisposable
        {
            public static ManualResetEventSlim Entered = new();
            public static ManualResetEventSlim Release = new();
            public static SlowToBuild? Last;
            public bool Disposed;

            public SlowToBuild()
            {
                Last = this;
                Entered.Set();
                Release.Wait();
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        [Test]
        public void Singleton_Finishing_After_Dispose_Started_Is_Disposed()
        {
            SlowToBuild.Entered = new ManualResetEventSlim();
            SlowToBuild.Release = new ManualResetEventSlim();
            SlowToBuild.Last = null;
            var resolver = new Resolver();
            resolver.RegisterSingleton<SlowToBuild>();
            var resolving = Task.Run(() =>
            {
                try
                {
                    resolver.GetInstance<SlowToBuild>();
                }
                catch (ObjectDisposedException)
                {
                }
            });
            Assert.That(SlowToBuild.Entered.Wait(5000), Is.True);

            resolver.Dispose();
            SlowToBuild.Release.Set();
            Assert.That(resolving.Wait(5000), Is.True);

            Assert.That(SlowToBuild.Last!.Disposed, Is.True);
        }

        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        private sealed class Resource : IDisposable
        {
            public static readonly List<Resource> Made = [];

            public Resource()
            {
                lock (Made)
                {
                    Made.Add(this);
                }
            }

            public bool Disposed { get; private set; }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private interface IAlias
        {
        }

        private sealed class Shared : IAlias
        {
            public volatile bool Ready;
        }

        private sealed class Owned : IAlias, IDisposable
        {
            public bool Disposed { get; private set; }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private sealed class Item
        {
        }

        private sealed class TakesTwoItems
        {
            public TakesTwoItems(Item first, Item second)
            {
                First = first;
                Second = second;
            }

            public Item First { get; }
            public Item Second { get; }
        }

        [Test]
        public void Two_Given_Objects_Of_One_Type_Fill_Two_Parameters_Of_That_Type()
        {
            var a = new Item();
            var b = new Item();
            var resolver = new Resolver();

            var made = resolver.Create<TakesTwoItems>(a, b);

            Assert.That(made.First, Is.SameAs(a));
            Assert.That(made.Second, Is.SameAs(b));
        }

        [Test]
        public void Singleton_Whose_Initializer_Throws_Is_Disposed_With_The_Resolver()
        {
            Resource.Made.Clear();
            var calls = 0;
            var resolver = new Resolver();
            resolver.RegisterSingleton<Resource>();
            resolver.RegisterInitializer<Resource>(_ =>
            {
                if (calls++ == 0)
                {
                    throw new InvalidOperationException("init failed");
                }
            });

            Assert.Throws<InvalidOperationException>(() => resolver.GetInstance<Resource>());
            resolver.GetInstance<Resource>();
            resolver.Dispose();

            Assert.That(Resource.Made, Has.Count.EqualTo(2));
            Assert.That(Resource.Made.All(resource => resource.Disposed), Is.True, "the first, failed instance leaked");
        }

        [Test]
        public void Two_Registrations_Returning_One_Object_Wait_For_Its_Initializer()
        {
            var entered = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var shared = new Shared();
            var resolver = new Resolver();
            resolver.RegisterSingleton<Shared>(() => shared);
            resolver.RegisterSingleton<IAlias>(() => shared);
            resolver.RegisterInitializer<Shared>(instance =>
            {
                entered.Set();
                release.Wait(Wait);
                instance.Ready = true;
            });

            var first = Task.Run(() => resolver.GetInstance<Shared>());
            Assert.That(entered.Wait(Wait), Is.True);
            var second = Task.Run(() => ((Shared)resolver.GetInstance<IAlias>()).Ready);

            var returnedEarly = second.Wait(TimeSpan.FromSeconds(1));
            release.Set();
            Assert.That(first.Wait(Wait), Is.True);
            Assert.That(second.Wait(Wait), Is.True);

            Assert.That(returnedEarly, Is.False, "the second caller got the object before its initializer finished");
        }

        [Test]
        public void Alias_Of_A_Registered_Instance_Is_Not_Disposed_When_Dispose_Races_It()
        {
            var entered = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var owned = new Owned();
            var resolver = new Resolver();
            resolver.RegisterInstance(owned);
            resolver.RegisterSingleton<IAlias>(() =>
            {
                entered.Set();
                release.Wait(Wait);
                return owned;
            });

            var resolving = Task.Run(() =>
            {
                try
                {
                    resolver.GetInstance<IAlias>();
                }
                catch (ObjectDisposedException)
                {
                }
            });
            Assert.That(entered.Wait(Wait), Is.True);
            resolver.Dispose();
            release.Set();
            Assert.That(resolving.Wait(Wait), Is.True);

            Assert.That(owned.Disposed, Is.False, "an object the caller owns was disposed by the resolver");
        }
    }
}
