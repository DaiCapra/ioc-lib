
using Artmann.Ioc;

namespace Artmann.Ioc.Tests
{
    // The order Container.Install initializes, sets up and disposes services in.
    public class InitOrderTests
    {
        private sealed class TestContainer : Container
        {
            private readonly Action<TestContainer> _register;

            public readonly Recorder Recorder = new();

            public TestContainer(Action<TestContainer> register)
            {
                _register = register;
            }

            // As an installer does.
            protected override void Setup()
            {
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                RegisterInstance(Recorder);
                _register(this);
            }
        }

        private sealed class Recorder
        {
            public readonly List<string> Calls = new();

            public List<string> Of(string call)
            {
                return Calls.Where(entry => entry.StartsWith(call + " ")).Select(entry => entry.Substring(call.Length + 1)).ToList();
            }
        }

        private abstract class Node : IDependency, IDisposable
        {
            private readonly Recorder _recorder;

            protected Node(Recorder recorder)
            {
                _recorder = recorder;
            }

            public virtual void Init()
            {
                _recorder.Calls.Add("Init " + GetType().Name);
            }

            public void Setup()
            {
                _recorder.Calls.Add("Setup " + GetType().Name);
            }

            public void Dispose()
            {
                _recorder.Calls.Add("Dispose " + GetType().Name);
            }
        }

        private sealed class A : Node
        {
            public A(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class B : Node
        {
            public B(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class C : Node
        {
            public C(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class NeedsBByConstructor : Node
        {
            public NeedsBByConstructor(Recorder recorder, B b) : base(recorder)
            {
            }
        }

        private sealed class NeedsBByInject : Node
        {
            [Inject] private readonly B _b;

            public NeedsBByInject(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class NeedsBByFactory : Node
        {
            public NeedsBByFactory(Recorder recorder, B b) : base(recorder)
            {
            }
        }

        private sealed class NeedsB : Node
        {
            public NeedsB(Recorder recorder, B b) : base(recorder)
            {
            }
        }

        private sealed class NeedsC : Node
        {
            public NeedsC(Recorder recorder, C c) : base(recorder)
            {
            }
        }

        private interface IFoo
        {
        }

        private sealed class Foo : Node, IFoo
        {
            public Foo(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class Spawner : Node
        {
            [Inject] private readonly Container _container;

            public Spawner(Recorder recorder) : base(recorder)
            {
            }

            public override void Init()
            {
                base.Init();
                _container.RegisterSingleton<Late>();
            }
        }

        private sealed class Late : Node
        {
            public Late(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class Unregistered : Node
        {
            public Unregistered(Recorder recorder) : base(recorder)
            {
            }
        }

        private sealed class UsesUnregistered : Node
        {
            [Inject] private readonly Container _container;

            public UsesUnregistered(Recorder recorder) : base(recorder)
            {
            }

            public override void Init()
            {
                base.Init();
                _container.GetInstance<Unregistered>();
            }
        }

        private static TestContainer Installed(Action<TestContainer> register)
        {
            var container = new TestContainer(register);
            container.Install();
            return container;
        }

        [Test]
        public void A_Constructor_Dependency_Registered_Later_Is_Initialized_First()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsBByConstructor>();
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "B", "NeedsBByConstructor" }));
        }

        [Test]
        public void An_Inject_Dependency_Registered_Later_Is_Initialized_First()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsBByInject>();
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "B", "NeedsBByInject" }));
        }

        [Test]
        public void A_Factory_Dependency_Registered_Later_Is_Initialized_First()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton(() => new NeedsBByFactory(c.Recorder, c.GetInstance<B>()));
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "B", "NeedsBByFactory" }));
        }

        [Test]
        public void Unrelated_Services_Keep_Registration_Order()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<C>();
                c.RegisterSingleton<A>();
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "C", "A", "B" }));
        }

        [Test]
        public void A_Dependency_Moves_Only_Before_Its_Holder()
        {
            // A and C are unrelated to NeedsB; only B is pulled ahead of it.
            using var container = Installed(c =>
            {
                c.RegisterSingleton<A>();
                c.RegisterSingleton<NeedsB>();
                c.RegisterSingleton<C>();
                c.RegisterSingleton<B>();
            });

            var order = container.Recorder.Of("Init");

            Assert.That(order.IndexOf("B"), Is.LessThan(order.IndexOf("NeedsB")));
            Assert.That(order.IndexOf("A"), Is.LessThan(order.IndexOf("C")));
            Assert.That(order, Is.EquivalentTo(new[] { "A", "NeedsB", "C", "B" }));
        }

        [Test]
        public void Setup_Follows_The_Order_Of_Init()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsBByConstructor>();
                c.RegisterSingleton<A>();
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Setup"), Is.EqualTo(container.Recorder.Of("Init")));
            Assert.That(container.Recorder.Of("Setup").IndexOf("B"), Is.LessThan(container.Recorder.Of("Setup").IndexOf("NeedsBByConstructor")));
        }

        [Test]
        public void An_Alias_Is_Initialized_Once_In_Place()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<A>();
                c.RegisterSingleton<IFoo>(c.GetInstance<Foo>);
                c.RegisterSingleton<Foo>();
                c.RegisterSingleton<B>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "A", "Foo", "B" }));
            Assert.That(container.Recorder.Of("Setup"), Is.EqualTo(new[] { "A", "Foo", "B" }));
        }

        [Test]
        public void A_Chain_Registered_Holder_First_Is_Initialized_Deepest_First()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<A>();
                c.RegisterSingleton<NeedsB>();
                c.RegisterSingleton<B>();
                c.RegisterSingleton<NeedsC>();
                c.RegisterSingleton<C>();
            });

            var order = container.Recorder.Of("Init");

            Assert.That(order.IndexOf("B"), Is.LessThan(order.IndexOf("NeedsB")));
            Assert.That(order.IndexOf("C"), Is.LessThan(order.IndexOf("NeedsC")));
        }

        [Test]
        public void A_Three_Link_Chain_Is_Initialized_From_The_End()
        {
            // NeedsB needs B, and B is made to need C through a factory: registered NeedsB, B, C gives C, B, NeedsB.
            using var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsB>();
                c.RegisterSingleton(() =>
                {
                    c.GetInstance<C>();
                    return new B(c.Recorder);
                });
                c.RegisterSingleton<C>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "C", "B", "NeedsB" }));
        }

        [Test]
        public void A_Service_Registered_During_Init_Is_Initialized_After_The_First_Wave()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<Spawner>();
                c.RegisterSingleton<A>();
            });

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "Spawner", "A", "Late" }));
        }

        [Test]
        public void Unregistered_Classes_Are_Not_In_The_Init_Order()
        {
            using var container = Installed(c => c.RegisterSingleton<UsesUnregistered>());

            Assert.That(container.Recorder.Of("Init"), Is.EqualTo(new[] { "UsesUnregistered" }));
            Assert.That(container.InitOrder.Select(service => service.GetType()), Is.EqualTo(new[] { typeof(UsesUnregistered) }));
        }

        [Test]
        public void InitOrder_Lists_The_Services_In_The_Order_Init_Ran()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsBByConstructor>();
                c.RegisterSingleton<A>();
                c.RegisterSingleton<B>();
            });

            var initialized = container.Recorder.Of("Init");
            var listed = container.InitOrder.Select(service => service.GetType().Name).ToList();

            Assert.That(listed, Is.EqualTo(initialized));
            Assert.That(listed, Is.EquivalentTo(new[] { "NeedsBByConstructor", "A", "B" }));
        }

        [Test]
        public void InitOrder_Lists_An_Alias_Once()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<IFoo>(c.GetInstance<Foo>);
                c.RegisterSingleton<Foo>();
            });

            Assert.That(container.InitOrder.Count, Is.EqualTo(1));
            Assert.That(container.InitOrder[0], Is.SameAs(container.GetInstance<Foo>()));
        }

        [Test]
        public void A_Holder_Is_Disposed_Before_Its_Dependency_Registered_Later()
        {
            var container = Installed(c =>
            {
                c.RegisterSingleton<NeedsB>();
                c.RegisterSingleton<B>();
            });

            container.Dispose();

            Assert.That(container.Recorder.Of("Dispose"), Is.EqualTo(new[] { "NeedsB", "B" }));
        }

        [Test]
        public void A_Holder_Is_Disposed_Before_Its_Dependency_Registered_Earlier()
        {
            var container = Installed(c =>
            {
                c.RegisterSingleton<B>();
                c.RegisterSingleton<NeedsB>();
            });

            container.Dispose();

            Assert.That(container.Recorder.Of("Dispose"), Is.EqualTo(new[] { "NeedsB", "B" }));
        }

        [Test]
        public void Registered_Instances_Are_Not_Disposed()
        {
            var instance = new Recorder();
            var container = new TestContainer(c => c.RegisterInstance(new B(instance)));
            container.Install();

            container.Dispose();

            Assert.That(instance.Of("Dispose"), Is.Empty);
        }

        private sealed class FlakyInit : IDependency
        {
            public static int Inits;

            public void Init()
            {
                Inits++;
                if (Inits == 1)
                {
                    throw new FormatException("first Init");
                }
            }

            public void Setup()
            {
            }
        }

        [Test]
        public void A_Retried_Install_Lists_A_Service_Whose_Init_Threw_Once_In_The_Init_Order()
        {
            FlakyInit.Inits = 0;
            using var container = new TestContainer(c => c.RegisterSingleton<FlakyInit>());

            Assert.Throws<FormatException>(() => container.Install());
            container.Install();

            Assert.That(container.InitOrder.Count(service => service is FlakyInit), Is.EqualTo(1));
        }

        [Test]
        public void A_Retried_Install_Runs_Setup_Again_When_It_Threw_Halfway()
        {
            var fail = true;
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<A>();
                if (fail)
                {
                    fail = false;
                    throw new FormatException("first Setup");
                }

                c.RegisterSingleton<B>();
            });

            Assert.Throws<FormatException>(() => container.Install());
            container.Install();

            Assert.That(container.InitOrder.Select(service => service.GetType()), Is.EquivalentTo(new[] { typeof(A), typeof(B) }));
        }
    }
}
