using Artmann.Ioc;

namespace Artmann.Ioc.Tests
{
    // What the container does: registrations, decorators, initializers and disposal.
    public class ContainerTests
    {
        private interface IService
        {
        }

        private sealed class Service : IService
        {
        }

        private sealed class OtherService : IService
        {
        }

        private sealed class Decorator : IService
        {
            public readonly IService Inner;

            public Decorator(IService inner)
            {
                Inner = inner;
            }
        }

        private sealed class Plain
        {
        }

        private sealed class Helper
        {
        }

        private sealed class Other
        {
        }

        private interface IUnregistered
        {
        }

        private abstract class AbstractThing
        {
        }

        private sealed class NeedsPlain
        {
            public readonly Plain Plain;

            public NeedsPlain(Plain plain)
            {
                Plain = plain;
            }
        }

        private sealed class Starter
        {
            public Helper Helper;
        }

        private sealed class TwoConstructors
        {
            public TwoConstructors()
            {
            }

            public TwoConstructors(Plain plain)
            {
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

        private sealed class InitA
        {
            public InitB B;
        }

        private sealed class InitB
        {
            public InitA A;
        }

        private sealed class RunawayException : Exception
        {
        }

        private sealed class Counter
        {
            private int _count;

            public int Count => _count;

            public void Add()
            {
                Interlocked.Increment(ref _count);
            }
        }

        private sealed class Slow
        {
            public Slow(Counter counter)
            {
                counter.Add();
                Thread.Sleep(100);
            }
        }

        private interface IAlias
        {
        }

        private sealed class AliasTarget : IAlias
        {
        }

        private interface ISomething
        {
        }

        private interface IOther
        {
        }

        private sealed class SomethingA : ISomething
        {
        }

        private sealed class SomethingB : ISomething
        {
        }

        private sealed class SomethingC : ISomething
        {
        }

        private sealed class SomethingD : ISomething, IOther
        {
        }

        private sealed class NotSomething
        {
        }

        private sealed class Log
        {
            public readonly List<string> Events = new();
        }

        private abstract class Disposable : IDisposable
        {
            private readonly Log _log;

            public int Disposed { get; private set; }

            protected Disposable(Log log)
            {
                _log = log;
                _log.Events.Add("create " + GetType().Name);
            }

            public void Dispose()
            {
                Disposed++;
                _log.Events.Add("dispose " + GetType().Name);
            }
        }

        private sealed class DisposableA : Disposable
        {
            public DisposableA(Log log) : base(log)
            {
            }
        }

        private sealed class DisposableB : Disposable
        {
            public DisposableB(Log log) : base(log)
            {
            }
        }

        private sealed class DisposableC : Disposable
        {
            public DisposableC(Log log) : base(log)
            {
            }
        }

        private sealed class NeverResolved : Disposable
        {
            public NeverResolved(Log log) : base(log)
            {
            }
        }

        private sealed class TransientDisposable : Disposable
        {
            public TransientDisposable(Log log) : base(log)
            {
            }
        }

        private interface IDisposableAlias : IDisposable
        {
        }

        private sealed class DisposableAliasTarget : Disposable, IDisposableAlias
        {
            public DisposableAliasTarget(Log log) : base(log)
            {
            }
        }

        private interface IDisposableService : IDisposable
        {
        }

        private sealed class DisposableService : Disposable, IDisposableService
        {
            public DisposableService(Log log) : base(log)
            {
            }
        }

        private sealed class DisposableDecorator : Disposable, IDisposableService
        {
            public readonly IDisposableService Inner;

            public DisposableDecorator(IDisposableService inner, Log log) : base(log)
            {
                Inner = inner;
            }
        }

        private static Resolver New()
        {
            return new Resolver();
        }

        private static Type[] RegisteredServiceTypes(Resolver container)
        {
            return container.GetCurrentRegistrations().Select(registration => registration.ServiceType).ToArray();
        }

        // Counts initializer calls per object, by reference.
        private static Dictionary<object, int> CountInitializers(Resolver container)
        {
            var calls = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            container.RegisterInitializer<object>(instance =>
            {
                lock (calls)
                {
                    calls[instance] = calls.GetValueOrDefault(instance) + 1;
                }
            });
            return calls;
        }

        // 1. Singleton identity

        [Test]
        public void Singleton_Of_Concrete_Is_Same_Each_Time()
        {
            using var container = New();
            container.RegisterSingleton<Plain>();

            Assert.That(container.GetInstance<Plain>(), Is.SameAs(container.GetInstance<Plain>()));
        }

        [Test]
        public void Singleton_Of_Service_And_Implementation_Is_Same_Each_Time()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();

            var first = container.GetInstance<IService>();

            Assert.That(first, Is.InstanceOf<Service>());
            Assert.That(container.GetInstance<IService>(), Is.SameAs(first));
        }

        [Test]
        public void Singleton_Of_Types_Is_Same_Each_Time()
        {
            using var container = New();
            container.RegisterSingleton(typeof(IService), typeof(Service));

            var first = container.GetInstance(typeof(IService));

            Assert.That(first, Is.InstanceOf<Service>());
            Assert.That(container.GetInstance(typeof(IService)), Is.SameAs(first));
            Assert.That(container.GetInstance<IService>(), Is.SameAs(first));
        }

        [Test]
        public void Singleton_Of_Factory_Is_Same_Each_Time()
        {
            using var container = New();
            container.RegisterSingleton<IService>(() => new Service());

            Assert.That(container.GetInstance<IService>(), Is.SameAs(container.GetInstance<IService>()));
        }

        // 2. Factory

        [Test]
        public void Factory_Runs_Once_And_Lazily()
        {
            using var container = New();
            var runs = 0;
            container.RegisterSingleton<IService>(() =>
            {
                runs++;
                return new Service();
            });

            Assert.That(runs, Is.EqualTo(0));

            container.GetInstance<IService>();
            container.GetInstance<IService>();

            Assert.That(runs, Is.EqualTo(1));
        }

        // 3. Instance

        [Test]
        public void Instance_Is_That_Object()
        {
            using var container = New();
            var service = new Service();
            container.RegisterInstance<IService>(service);

            Assert.That(container.GetInstance<IService>(), Is.SameAs(service));
            Assert.That(container.GetInstance<IService>(), Is.SameAs(service));
        }

        // 4. Unregistered concrete classes

        [Test]
        public void Unregistered_Class_Is_New_Each_Time()
        {
            using var container = New();

            Assert.That(container.GetInstance<Plain>(), Is.Not.SameAs(container.GetInstance<Plain>()));
        }

        [Test]
        public void Unregistered_Class_Is_Not_Listed_Once_Resolved()
        {
            using var container = New();
            container.RegisterSingleton<Other>();

            container.GetInstance<Plain>();
            container.GetInstance<Plain>();

            Assert.That(RegisteredServiceTypes(container), Is.EqualTo(new[] { typeof(Other) }));
        }

        [Test]
        public void Explicit_Registration_Of_A_Class_Nobody_Resolved_Is_Listed()
        {
            using var container = New();
            container.RegisterSingleton<Other>();
            container.RegisterSingleton<Plain>();

            Assert.That(RegisteredServiceTypes(container), Is.EqualTo(new[] { typeof(Other), typeof(Plain) }));
        }

        // 5. Unregistered classes reached indirectly

        [Test]
        public void Unregistered_Constructor_Parameter_Is_Not_Listed()
        {
            // Classes reached only as a constructor parameter (or asked for directly) are not registrations.
            using var container = New();
            container.RegisterSingleton<Other>();

            container.GetInstance<NeedsPlain>();

            Assert.That(RegisteredServiceTypes(container), Is.EqualTo(new[] { typeof(Other) }));
        }

        [Test]
        public void Singleton_With_Unregistered_Constructor_Parameter()
        {
            // The singleton gets its own instance of the unregistered class and keeps it.
            using var container = New();
            container.RegisterSingleton<NeedsPlain>();

            var first = container.GetInstance<NeedsPlain>();

            Assert.That(first.Plain, Is.Not.Null);
            Assert.That(container.GetInstance<NeedsPlain>().Plain, Is.SameAs(first.Plain));
        }

        [Test]
        public void Unregistered_Class_Resolved_In_Initializer_Is_Not_Listed()
        {
            // A class resolved from inside an initializer is not added to the registrations.
            using var container = New();
            container.RegisterSingleton<Starter>();
            container.RegisterInitializer<Starter>(starter => starter.Helper = container.GetInstance<Helper>());

            var resolved = container.GetInstance<Starter>();

            Assert.That(resolved.Helper, Is.Not.Null);
            Assert.That(RegisteredServiceTypes(container), Does.Not.Contain(typeof(Helper)));
        }

        // 6. Unregistered abstractions

        [Test]
        public void Unregistered_Interface_Throws()
        {
            using var container = New();

            Assert.That(() => container.GetInstance<IUnregistered>(), Throws.Exception);
        }

        [Test]
        public void Unregistered_Abstract_Class_Throws()
        {
            using var container = New();

            Assert.That(() => container.GetInstance<AbstractThing>(), Throws.Exception);
        }

        // 7. Overrides

        [Test]
        public void Last_Registration_Wins()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterSingleton<IService, OtherService>();

            Assert.That(container.GetInstance<IService>(), Is.InstanceOf<OtherService>());
        }

        [Test]
        public void Override_Keeps_Count_And_Place()
        {
            // An override replaces the registration in place; the count doesn't change.
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterSingleton<Plain>();
            container.RegisterSingleton<IService>(() => new OtherService());

            Assert.That(RegisteredServiceTypes(container), Is.EqualTo(new[] { typeof(IService), typeof(Plain) }));
            Assert.That(container.GetInstance<IService>(), Is.InstanceOf<OtherService>());
        }

        // 8. Constructors

        [Test]
        public void Constructor_Gets_Its_Dependencies()
        {
            using var container = New();
            container.RegisterSingleton<Plain>();
            container.RegisterSingleton<NeedsPlain>();

            Assert.That(container.GetInstance<NeedsPlain>().Plain, Is.SameAs(container.GetInstance<Plain>()));
        }

        [Test]
        public void Two_Public_Constructors_Registered()
        {
            // Registering it works; the first resolve throws.
            using var container = New();

            container.RegisterSingleton<TwoConstructors>();

            Assert.That(() => container.GetInstance<TwoConstructors>(), Throws.Exception);
        }

        [Test]
        public void Two_Public_Constructors_Fail_When_Unregistered()
        {
            using var container = New();

            Assert.That(() => container.GetInstance<TwoConstructors>(), Throws.Exception);
        }

        // 9. Decorators

        [Test]
        public void Decorator_Wraps_Service()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterDecorator<IService, Decorator>();

            var resolved = container.GetInstance<IService>();

            Assert.That(resolved, Is.InstanceOf<Decorator>());
            Assert.That(((Decorator)resolved).Inner, Is.InstanceOf<Service>());
        }

        [Test]
        public void Decorator_Registered_Before_Service_Applies()
        {
            using var container = New();
            container.RegisterDecorator<IService, Decorator>();
            container.RegisterSingleton<IService, Service>();

            var resolved = container.GetInstance<IService>();

            Assert.That(resolved, Is.InstanceOf<Decorator>());
            Assert.That(((Decorator)resolved).Inner, Is.InstanceOf<Service>());
        }

        [Test]
        public void Decorator_Stays_When_Service_Is_Overridden()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterDecorator<IService, Decorator>();
            container.RegisterSingleton<IService, OtherService>();

            var resolved = container.GetInstance<IService>();

            Assert.That(resolved, Is.InstanceOf<Decorator>());
            Assert.That(((Decorator)resolved).Inner, Is.InstanceOf<OtherService>());
        }

        [Test]
        public void Implementation_Resolved_Directly_Is_Not_Decorated()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterDecorator<IService, Decorator>();

            var decorator = (Decorator)container.GetInstance<IService>();
            var direct = container.GetInstance<Service>();

            Assert.That(direct, Is.InstanceOf<Service>());
            // The implementation type resolves as its own transient, not the decorated singleton.
            Assert.That(direct, Is.Not.SameAs(decorator.Inner));
        }

        [Test]
        public void Decorated_Service_Is_Same_Each_Time()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.RegisterDecorator<IService, Decorator>();

            var first = (Decorator)container.GetInstance<IService>();
            var second = (Decorator)container.GetInstance<IService>();

            Assert.That(second, Is.SameAs(first));
            Assert.That(second.Inner, Is.SameAs(first.Inner));
        }

        [Test]
        public void Decorator_On_Instance()
        {
            // A RegisterInstance service is decorated.
            using var container = New();
            var service = new Service();
            container.RegisterInstance<IService>(service);
            container.RegisterDecorator<IService, Decorator>();

            var resolved = container.GetInstance<IService>();

            Assert.That(resolved, Is.InstanceOf<Decorator>());
            Assert.That(((Decorator)resolved).Inner, Is.SameAs(service));
        }

        [Test]
        public void Decorator_On_Factory()
        {
            // A Func service is decorated, by one decorator instance.
            using var container = New();
            var service = new Service();
            container.RegisterSingleton<IService>(() => service);
            container.RegisterDecorator<IService, Decorator>();

            var resolved = container.GetInstance<IService>();

            Assert.That(resolved, Is.InstanceOf<Decorator>());
            Assert.That(((Decorator)resolved).Inner, Is.SameAs(service));
            Assert.That(container.GetInstance<IService>(), Is.SameAs(resolved));
        }

        // 10. Initializers

        [Test]
        public void Initializer_Runs_Once_On_Singleton()
        {
            using var container = New();
            var calls = CountInitializers(container);
            container.RegisterSingleton<Plain>();

            var resolved = container.GetInstance<Plain>();
            container.GetInstance<Plain>();

            Assert.That(calls.GetValueOrDefault(resolved), Is.EqualTo(1));
        }

        [Test]
        public void Initializer_Runs_Once_On_Each_Transient()
        {
            using var container = New();
            var calls = CountInitializers(container);

            var first = container.GetInstance<Plain>();
            var second = container.GetInstance<Plain>();

            Assert.That(calls.GetValueOrDefault(first), Is.EqualTo(1));
            Assert.That(calls.GetValueOrDefault(second), Is.EqualTo(1));
        }

        [Test]
        public void Initializer_Runs_On_Decorator_And_Inner()
        {
            using var container = New();
            var calls = CountInitializers(container);
            container.RegisterSingleton<IService, Service>();
            container.RegisterDecorator<IService, Decorator>();

            var decorator = (Decorator)container.GetInstance<IService>();
            container.GetInstance<IService>();

            Assert.That(calls.GetValueOrDefault(decorator), Is.EqualTo(1));
            Assert.That(calls.GetValueOrDefault(decorator.Inner), Is.EqualTo(1));
        }

        [Test]
        public void Initializer_On_Factory_Result()
        {
            // Initializers run on a Func result, once for a singleton.
            using var container = New();
            var calls = CountInitializers(container);
            container.RegisterSingleton<IService>(() => new Service());

            var resolved = container.GetInstance<IService>();
            container.GetInstance<IService>();

            Assert.That(calls.GetValueOrDefault(resolved), Is.EqualTo(1));
        }

        [Test]
        public void Initializer_On_Instance()
        {
            // Initializers run on a RegisterInstance object once, at its first resolve.
            using var container = New();
            var calls = CountInitializers(container);
            var service = new Service();
            container.RegisterInstance<IService>(service);

            Assert.That(calls.GetValueOrDefault(service), Is.EqualTo(0), "at registration");

            container.GetInstance<IService>();

            Assert.That(calls.GetValueOrDefault(service), Is.EqualTo(1), "after the first resolve");

            container.GetInstance<IService>();

            Assert.That(calls.GetValueOrDefault(service), Is.EqualTo(1), "after the second resolve");
        }

        [Test]
        public void Initializer_On_Alias_Target()
        {
            // Once: the container doesn't initialize an object it already has.
            using var container = New();
            var calls = CountInitializers(container);
            container.RegisterSingleton<AliasTarget>();
            container.RegisterSingleton<IAlias>(() => container.GetInstance<AliasTarget>());

            var target = container.GetInstance<AliasTarget>();
            var alias = container.GetInstance<IAlias>();

            Assert.That(alias, Is.SameAs(target));
            Assert.That(calls.GetValueOrDefault(target), Is.EqualTo(1));
        }

        [Test]
        public void Typed_Initializer_Runs_On()
        {
            // Matches the object's runtime type, not the type it was registered as, so the Func's SomethingD gets it too.
            using var container = New();
            var calls = new List<object>();
            container.RegisterInitializer<ISomething>(calls.Add);
            container.RegisterSingleton<ISomething, SomethingA>();
            container.RegisterSingleton<SomethingB>();
            container.RegisterSingleton<IOther>(() => new SomethingD());
            container.RegisterSingleton<NotSomething>();

            var a = container.GetInstance<ISomething>();
            var b = container.GetInstance<SomethingB>();
            var c = container.GetInstance<SomethingC>();
            var d = container.GetInstance<IOther>();
            container.GetInstance<NotSomething>();

            Assert.That(calls, Is.EqualTo(new object[] { a, b, c, d }));
        }

        // 11. Cycles

        [Test]
        public void Constructor_Cycle_Throws()
        {
            using var container = New();
            container.RegisterSingleton<CycleA>();
            container.RegisterSingleton<CycleB>();

            var thrown = Assert.Catch(() => container.GetInstance<CycleA>());

            // The message names both types.
            Assert.That(thrown.Message, Does.Contain(nameof(CycleA)).And.Contain(nameof(CycleB)));
        }

        [Test]
        public void Initializer_Cycle()
        {
            // Throws when InitB's initializer asks for InitA again, after one run of each.
            using var container = New();
            var runs = 0;
            container.RegisterSingleton<InitA>();
            container.RegisterSingleton<InitB>();
            container.RegisterInitializer<InitA>(a =>
            {
                if (++runs > 50)
                {
                    throw new RunawayException();
                }
                a.B = container.GetInstance<InitB>();
            });
            container.RegisterInitializer<InitB>(b =>
            {
                if (++runs > 50)
                {
                    throw new RunawayException();
                }
                b.A = container.GetInstance<InitA>();
            });

            var thrown = Assert.Catch(() => container.GetInstance<InitA>());

            Assert.That(runs, Is.EqualTo(2));
            Assert.That(thrown.Message, Does.Contain(nameof(InitA)));
        }

        // 12. Dispose

        [Test]
        public void Dispose_Disposes_Singletons_In_Reverse_Creation_Order()
        {
            // Reverse creation order, not reverse registration order.
            var container = New();
            var log = new Log();
            container.RegisterInstance(log);
            container.RegisterSingleton<DisposableA>();
            container.RegisterSingleton<DisposableB>();
            container.RegisterSingleton<DisposableC>();
            var c = container.GetInstance<DisposableC>();
            var a = container.GetInstance<DisposableA>();
            var b = container.GetInstance<DisposableB>();
            log.Events.Clear();

            container.Dispose();

            Assert.That(log.Events, Is.EqualTo(new[] { "dispose DisposableB", "dispose DisposableA", "dispose DisposableC" }));
            Assert.That(new[] { a.Disposed, b.Disposed, c.Disposed }, Is.EqualTo(new[] { 1, 1, 1 }));
        }

        [Test]
        public void Dispose_Skips_Instance()
        {
            // A RegisterInstance object is not disposed.
            var container = New();
            var log = new Log();
            var instance = new DisposableA(log);
            container.RegisterInstance(instance);
            container.GetInstance<DisposableA>();

            container.Dispose();

            Assert.That(instance.Disposed, Is.EqualTo(0));
        }

        [Test]
        public void Dispose_Of_Factory_Singleton()
        {
            // A Func singleton is disposed once.
            var container = New();
            var log = new Log();
            var instance = new DisposableA(log);
            container.RegisterSingleton(() => instance);
            container.GetInstance<DisposableA>();

            container.Dispose();

            Assert.That(instance.Disposed, Is.EqualTo(1));
        }

        [Test]
        public void Dispose_Of_Transient()
        {
            // Transients are not tracked or disposed.
            var container = New();
            container.RegisterInstance(new Log());
            var first = container.GetInstance<TransientDisposable>();
            var second = container.GetInstance<TransientDisposable>();

            container.Dispose();

            Assert.That(new[] { first.Disposed, second.Disposed }, Is.EqualTo(new[] { 0, 0 }));
        }

        [Test]
        public void Dispose_Of_Alias()
        {
            // Disposed once, though two registrations hold it.
            var container = New();
            container.RegisterInstance(new Log());
            container.RegisterSingleton<DisposableAliasTarget>();
            container.RegisterSingleton<IDisposableAlias>(() => container.GetInstance<DisposableAliasTarget>());
            var target = container.GetInstance<DisposableAliasTarget>();
            container.GetInstance<IDisposableAlias>();

            container.Dispose();

            Assert.That(target.Disposed, Is.EqualTo(1));
        }

        [Test]
        public void Dispose_Of_Decorator_And_Inner()
        {
            var container = New();
            var log = new Log();
            container.RegisterInstance(log);
            container.RegisterSingleton<IDisposableService, DisposableService>();
            container.RegisterDecorator<IDisposableService, DisposableDecorator>();
            var decorator = (DisposableDecorator)container.GetInstance<IDisposableService>();
            log.Events.Clear();

            container.Dispose();

            Assert.That(decorator.Disposed, Is.EqualTo(1));
            Assert.That(((DisposableService)decorator.Inner).Disposed, Is.EqualTo(1));
            Assert.That(log.Events, Is.EqualTo(new[] { "dispose DisposableDecorator", "dispose DisposableService" }));
        }

        [Test]
        public void Dispose_Does_Not_Create_Unresolved()
        {
            var container = New();
            var log = new Log();
            container.RegisterInstance(log);
            container.RegisterSingleton<NeverResolved>();

            container.Dispose();

            Assert.That(log.Events, Is.Empty);
        }

        // 13. After dispose

        [Test]
        public void Resolve_After_Dispose_Throws()
        {
            // Throws ObjectDisposedException, even for a singleton already created.
            var container = New();
            container.RegisterSingleton<Plain>();
            container.GetInstance<Plain>();

            container.Dispose();

            Assert.That(() => container.GetInstance<Plain>(), Throws.TypeOf<ObjectDisposedException>());
        }

        // 14. Registering after the first resolve

        [Test]
        public void New_Service_After_First_Resolve()
        {
            using var container = New();
            container.RegisterSingleton<Plain>();
            container.GetInstance<Plain>();

            container.RegisterSingleton<Other>();

            Assert.That(container.GetInstance<Other>(), Is.SameAs(container.GetInstance<Other>()));
        }

        [Test]
        public void Replacing_Created_Singleton_Throws()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.GetInstance<IService>();

            Assert.That(() => container.RegisterSingleton<IService, OtherService>(), Throws.Exception);
            Assert.That(container.GetInstance<IService>(), Is.InstanceOf<Service>());
        }

        [Test]
        public void Decorating_Created_Singleton_Throws()
        {
            using var container = New();
            container.RegisterSingleton<IService, Service>();
            container.GetInstance<IService>();

            Assert.That(() => container.RegisterDecorator<IService, Decorator>(), Throws.Exception);
            Assert.That(container.GetInstance<IService>(), Is.InstanceOf<Service>());
        }

        // 15. Threads

        [Test]
        public void Two_Threads_Get_The_Same_Singleton()
        {
            using var container = New();
            var counter = new Counter();
            container.RegisterInstance(counter);
            container.RegisterSingleton<Slow>();
            var barrier = new Barrier(2);
            var results = new Slow[2];
            var errors = new Exception[2];
            var threads = Enumerable.Range(0, 2)
                .Select(i => new Thread(() =>
                {
                    try
                    {
                        barrier.SignalAndWait();
                        results[i] = container.GetInstance<Slow>();
                    }
                    catch (Exception exception)
                    {
                        errors[i] = exception;
                    }
                }))
                .ToList();

            threads.ForEach(thread => thread.Start());
            foreach (var thread in threads)
            {
                Assert.That(thread.Join(TimeSpan.FromSeconds(10)), Is.True);
            }

            Assert.That(errors, Is.All.Null);
            Assert.That(results[0], Is.Not.Null);
            Assert.That(results[1], Is.SameAs(results[0]));
            Assert.That(counter.Count, Is.EqualTo(1));
        }

        // 16. Registration order

        [Test]
        public void Registrations_Are_In_Registration_Order()
        {
            // In registration order, RegisterInstance and Func services included.
            using var container = New();
            container.RegisterSingleton<Plain>();
            container.RegisterInstance<IService>(new Service());
            container.RegisterSingleton<IAlias>(() => new AliasTarget());
            container.RegisterSingleton(typeof(ISomething), typeof(SomethingA));
            container.RegisterSingleton<Other>();

            Assert.That(RegisteredServiceTypes(container), Is.EqualTo(new[]
            {
                typeof(Plain), typeof(IService), typeof(IAlias), typeof(ISomething), typeof(Other),
            }));
        }
    }
}
