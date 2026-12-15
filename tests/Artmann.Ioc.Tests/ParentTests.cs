namespace Artmann.Ioc.Tests
{
    // A container with a parent: what it takes from the parent, what it owns, and how lists, install and verify treat both.
    public class ParentTests
    {
        private sealed class TestContainer : Container
        {
            public TestContainer(Action<TestContainer> register) : this(null, register)
            {
            }

            // Registers at once, so what a test resolves is there without an install.
            public TestContainer(Container? parent, Action<TestContainer> register) : base(parent)
            {
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                register(this);
            }
        }

        // Registers in Setup, as an installer does.
        private sealed class Installer : Container
        {
            private readonly Action<Installer> _register;

            public Installer(Container? parent, Action<Installer> register) : base(parent)
            {
                _register = register;
            }

            protected override void Setup()
            {
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                _register(this);
            }
        }

        public interface IPart
        {
        }

        public class Plain
        {
        }

        public class Other
        {
        }

        public class PartA : IPart, IDependency
        {
            public int Inits;
            public int Setups;

            public void Init()
            {
                Inits++;
            }

            public void Setup()
            {
                Setups++;
            }
        }

        public class PartB : IPart, IDependency
        {
            public int Inits;

            public void Init()
            {
                Inits++;
            }

            public void Setup()
            {
            }
        }

        public class PartC : IPart
        {
        }

        public class Disposable : IDisposable
        {
            public int Disposed;

            public void Dispose()
            {
                Disposed++;
            }
        }

        public class NeedsPlain
        {
            public readonly Plain Plain;

            public NeedsPlain(Plain plain)
            {
                Plain = plain;
            }
        }

        public class NeedsDisposable
        {
            public readonly Disposable Disposable;

            public NeedsDisposable(Disposable disposable)
            {
                Disposable = disposable;
            }
        }

        public class Decorated : Plain
        {
        }

        public class Decorator : Decorated
        {
            public Decorator(Decorated inner)
            {
            }
        }

        public class Holder
        {
            public readonly IReadOnlyList<IPart> Parts;

            public Holder(IReadOnlyList<IPart> parts)
            {
                Parts = parts;
            }
        }

        public class CycleA
        {
            public CycleA(CycleB b)
            {
            }
        }

        public class CycleB
        {
            public CycleB(CycleA a)
            {
            }
        }

        public class TaggedInitializer
        {
            public string? Tag;
        }

        [Test]
        public void A_Child_Takes_A_Registered_Type_From_The_Parent()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, _ => { });
            parent.Install();
            child.Install();

            Assert.That(child.GetInstance<Plain>(), Is.SameAs(parent.GetInstance<Plain>()));
        }

        [Test]
        public void A_Child_Takes_A_Type_From_A_Grandparent()
        {
            using var grand = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var parent = new TestContainer(grand, _ => { });
            using var child = new TestContainer(parent, _ => { });

            Assert.That(child.GetInstance<Plain>(), Is.SameAs(grand.GetInstance<Plain>()));
        }

        [Test]
        public void A_Transient_In_The_Parent_Is_Made_By_The_Parent()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterInitializer<TaggedInitializer>(t => t.Tag = "parent");
                c.RegisterTransient<TaggedInitializer>();
            });
            using var child = new TestContainer(parent, c => c.RegisterInitializer<TaggedInitializer>(t => t.Tag += "+child"));

            Assert.That(child.GetInstance<TaggedInitializer>().Tag, Is.EqualTo("parent"));
        }

        [Test]
        public void The_Parent_Builds_What_It_Provides_With_Its_Own_Registrations()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<Plain>();
                c.RegisterSingleton<NeedsPlain>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<Plain, Decorated>());

            Assert.That(child.GetInstance<NeedsPlain>().Plain, Is.SameAs(parent.GetInstance<Plain>()));
            Assert.That(child.GetInstance<Plain>(), Is.TypeOf<Decorated>());
            Assert.That(parent.GetInstance<Plain>(), Is.Not.TypeOf<Decorated>());
        }

        [Test]
        public void A_Type_Nobody_Registers_Is_A_Copy_For_Each_Holder_Made_By_The_Child()
        {
            using var parent = new TestContainer(_ => { });
            using var child = new TestContainer(parent, c =>
            {
                c.RegisterSingleton<NeedsPlain>();
                c.RegisterInitializer<Plain>(_ => { });
            });

            var first = child.Create<NeedsPlain>();
            var second = child.Create<NeedsPlain>();

            Assert.That(first.Plain, Is.Not.SameAs(second.Plain));
            Assert.That(parent.GetCurrentRegistrations().Select(r => r.ServiceType), Does.Not.Contain(typeof(Plain)));
        }

        [Test]
        public void The_Childs_Initializers_Run_On_Its_Copies_And_The_Parents_Do_Not()
        {
            var parentSaw = 0;
            var childSaw = 0;
            using var parent = new TestContainer(c => c.RegisterInitializer<Other>(_ => parentSaw++));
            using var child = new TestContainer(parent, c => c.RegisterInitializer<Other>(_ => childSaw++));

            child.GetInstance<Other>();

            Assert.That(childSaw, Is.EqualTo(1));
            Assert.That(parentSaw, Is.EqualTo(0));
        }

        [Test]
        public void A_Child_Registration_Wins_Over_The_Parent()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<Plain, Decorated>());

            Assert.That(child.GetInstance<Plain>(), Is.TypeOf<Decorated>());
            Assert.That(parent.GetInstance<Plain>(), Is.Not.SameAs(child.GetInstance<Plain>()));
        }

        [Test]
        public void A_Child_Transient_Wins_Over_The_Parent()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c => c.RegisterTransient<Plain>());

            Assert.That(child.GetInstance<Plain>(), Is.Not.SameAs(child.GetInstance<Plain>()));
            Assert.That(child.GetInstance<Plain>(), Is.Not.SameAs(parent.GetInstance<Plain>()));
        }

        [Test]
        public void A_Parent_Singleton_Never_Sees_The_Childs_Override()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<Plain>();
                c.RegisterSingleton<NeedsPlain>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<Plain, Decorated>());

            Assert.That(child.GetInstance<NeedsPlain>().Plain, Is.Not.TypeOf<Decorated>());
        }

        [Test]
        public void A_Child_Service_Gets_The_Childs_Override()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c =>
            {
                c.RegisterSingleton<Plain, Decorated>();
                c.RegisterSingleton<NeedsPlain>();
            });

            Assert.That(child.GetInstance<NeedsPlain>().Plain, Is.TypeOf<Decorated>());
        }

        [Test]
        public void Disposing_The_Child_Leaves_The_Parents_Objects_Alone()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Disposable>());
            var child = new TestContainer(parent, c => c.RegisterSingleton<NeedsDisposable>());
            var fromParent = child.GetInstance<NeedsDisposable>().Disposable;

            child.Dispose();

            Assert.That(fromParent.Disposed, Is.EqualTo(0));
            Assert.That(parent.GetInstance<Disposable>(), Is.SameAs(fromParent));
        }

        [Test]
        public void Disposing_The_Child_Disposes_What_It_Made()
        {
            using var parent = new TestContainer(_ => { });
            var child = new TestContainer(parent, c => c.RegisterSingleton<Disposable>());
            var own = child.GetInstance<Disposable>();

            child.Dispose();

            Assert.That(own.Disposed, Is.EqualTo(1));
        }

        [Test]
        public void Disposing_The_Parent_Disposes_Its_Objects_And_Not_The_Child()
        {
            var parent = new TestContainer(c => c.RegisterSingleton<Disposable>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<Other>());
            var fromParent = child.GetInstance<Disposable>();
            var own = child.GetInstance<Other>();

            parent.Dispose();

            Assert.That(fromParent.Disposed, Is.EqualTo(1));
            Assert.That(child.GetInstance<Other>(), Is.SameAs(own));
        }

        [Test]
        public void Asking_A_Disposed_Parent_Throws_Its_ObjectDisposedException()
        {
            var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, _ => { });
            parent.Dispose();

            Assert.Throws<ObjectDisposedException>(() => child.GetInstance<Plain>());
        }

        [Test]
        public void Install_Runs_Init_And_Setup_Only_On_The_Childs_Services()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<PartA>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartB>());

            child.Install();

            Assert.That(parent.GetInstance<PartA>().Inits, Is.EqualTo(0));
            Assert.That(parent.GetInstance<PartA>().Setups, Is.EqualTo(0));
            Assert.That(child.GetInstance<PartB>().Inits, Is.EqualTo(1));
            Assert.That(child.InitOrder.OfType<PartB>().Count(), Is.EqualTo(1));
            Assert.That(child.InitOrder.OfType<PartA>(), Is.Empty);
        }

        [Test]
        public void The_Childs_Registrations_Are_Its_Own()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<PartA>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartB>());
            parent.Install();
            child.Install();

            Assert.That(child.GetCurrentRegistrations().Select(r => r.ServiceType), Does.Not.Contain(typeof(PartA)));
            Assert.That(child.GetCurrentRegistrations().Select(r => r.ServiceType), Does.Contain(typeof(PartB)));
        }

        [Test]
        public void GetInstancesOf_Lists_The_Parents_First_Then_The_Childs()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<PartC>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartB>());

            var parts = child.GetInstancesOf<IPart>();

            Assert.That(parts.Select(p => p.GetType()), Is.EqualTo(new[] { typeof(PartA), typeof(PartC), typeof(PartB) }));
            Assert.That(parts[0], Is.SameAs(parent.GetInstance<PartA>()));
        }

        [Test]
        public void GetInstancesOf_Goes_Up_Through_Every_Parent()
        {
            using var grand = new TestContainer(c => c.RegisterSingleton<PartA>());
            using var parent = new TestContainer(grand, c => c.RegisterSingleton<PartC>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartB>());

            Assert.That(child.GetInstancesOf<IPart>().Select(p => p.GetType()),
                Is.EqualTo(new[] { typeof(PartA), typeof(PartC), typeof(PartB) }));
        }

        [Test]
        public void An_Overridden_Type_Is_In_The_List_As_The_Childs_Instance_Only()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<PartC>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartA>());

            var parts = child.GetInstancesOf<IPart>();

            Assert.That(parts, Has.Count.EqualTo(2));
            Assert.That(parts[0], Is.TypeOf<PartC>());
            Assert.That(parts[1], Is.SameAs(child.GetInstance<PartA>()));
            Assert.That(parts, Does.Not.Contain(parent.GetInstance<PartA>()));
        }

        [Test]
        public void The_List_Has_Each_Object_Once()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<IPart>(() => c.GetInstance<PartA>());
            });
            using var child = new TestContainer(parent, _ => { });

            Assert.That(child.GetInstancesOf<IPart>(), Has.Count.EqualTo(1));
        }

        [Test]
        public void An_Injected_List_Holds_The_Parents_Services_Then_The_Childs()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<PartA>());
            using var child = new TestContainer(parent, c =>
            {
                c.RegisterSingleton<PartB>();
                c.RegisterSingleton<Holder>();
            });
            parent.Install();
            child.Install();

            var parts = child.GetInstance<Holder>().Parts;

            Assert.That(parts.Select(p => p.GetType()), Is.EqualTo(new[] { typeof(PartA), typeof(PartB) }));
        }

        [Test]
        public void A_List_The_Child_Does_Not_Register_Is_The_Childs_Own()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<Holder>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<PartB>());
            parent.Install();
            child.Install();

            Assert.That(parent.GetInstance<Holder>().Parts.Select(p => p.GetType()), Is.EqualTo(new[] { typeof(PartA) }));
            Assert.That(child.Create<Holder>().Parts, Has.Count.EqualTo(2));
        }

        [Test]
        public void A_Decorator_In_The_Child_Decorates_The_Childs_Own_Registration()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Decorated>());
            using var child = new TestContainer(parent, c =>
            {
                c.RegisterSingleton<Decorated>();
                c.RegisterDecorator<Decorated, Decorator>();
            });

            Assert.That(child.GetInstance<Decorated>(), Is.TypeOf<Decorator>());
            Assert.That(parent.GetInstance<Decorated>(), Is.Not.TypeOf<Decorator>());
        }

        [Test]
        public void A_Child_Decorator_For_A_Parents_Service_Throws_When_Resolved()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Decorated>());
            using var child = new TestContainer(parent, c => c.RegisterDecorator<Decorated, Decorator>());

            var e = Assert.Throws<InvalidOperationException>(() => child.GetInstance<Decorated>());

            Assert.That(e!.Message, Does.Contain("Decorated"));
            Assert.That(e.Message, Does.Contain("decorators apply to the container's own registrations"));
        }

        [Test]
        public void A_Parent_Decorator_Applies_To_What_The_Child_Takes()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<Decorated>();
                c.RegisterDecorator<Decorated, Decorator>();
            });
            using var child = new TestContainer(parent, _ => { });

            Assert.That(child.GetInstance<Decorated>(), Is.TypeOf<Decorator>());
        }

        [Test]
        public void Resolving_Through_The_Parent_Is_No_Cycle()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<NeedsPlain>());

            Assert.DoesNotThrow(() => child.GetInstance<NeedsPlain>());
        }

        [Test]
        public void A_Cycle_In_The_Child_Is_Still_Found()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c =>
            {
                c.RegisterSingleton<CycleA>();
                c.RegisterSingleton<CycleB>();
            });

            var e = Assert.Throws<InvalidOperationException>(() => child.GetInstance<CycleA>());

            Assert.That(e!.Message, Does.Contain("Dependency cycle"));
        }

        [Test]
        public void Verify_Accepts_A_Need_The_Parent_Registers()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Plain>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<NeedsPlain>());

            Assert.DoesNotThrow(child.Verify);
        }

        [Test]
        public void A_Child_Sets_Up_A_Parent_Installer_That_Has_Not_Installed()
        {
            using var parent = new Installer(null, c => c.RegisterSingleton<Plain>());
            using var child = new Installer(parent, c => c.RegisterSingleton<NeedsPlain>());

            Assert.DoesNotThrow(child.Verify);
            child.Install();

            Assert.That(child.GetInstance<Plain>(), Is.SameAs(parent.GetInstance<Plain>()));
            Assert.That(parent.IsInstalled, Is.False);
        }

        [Test]
        public void A_Parent_Set_Up_By_Its_Child_Installs_Later_Without_Registering_Again()
        {
            var registrations = 0;
            using var parent = new Installer(null, c =>
            {
                registrations++;
                c.RegisterSingleton<Plain>();
            });
            using var child = new Installer(parent, _ => { });

            child.Install();
            parent.Install();

            Assert.That(registrations, Is.EqualTo(1));
        }

        [Test]
        public void Verify_Still_Reports_A_Need_Nobody_Registers()
        {
            using var parent = new TestContainer(_ => { });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<NeedsMissing>());

            var e = Assert.Throws<VerifyException>(child.Verify);

            Assert.That(e!.Message, Does.Contain("IMissing"));
        }

        public interface IMissing
        {
        }

        public class NeedsMissing
        {
            public NeedsMissing(IMissing missing)
            {
            }
        }

        [Test]
        public void Verify_Reports_A_Child_Decorator_For_A_Service_Only_The_Parent_Registers()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<Decorated>());
            using var child = new TestContainer(parent, c => c.RegisterDecorator<Decorated, Decorator>());
            parent.Verify();

            var e = Assert.Throws<VerifyException>(child.Verify);

            Assert.That(e!.Message, Does.Contain("Decorated is registered in the parent"));
        }

        [Test]
        public void Verify_Reports_A_Parent_Service_That_Needs_What_Only_The_Child_Registers()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<NeedsMissing>());
            using var child = new TestContainer(parent, c => c.RegisterSingleton<IMissing, Missing>());

            var e = Assert.Throws<VerifyException>(child.Verify);

            Assert.That(e!.Message, Does.Contain("NeedsMissing (in the parent) needs IMissing, which only the child registers"));
        }

        public class Missing : IMissing
        {
        }

        [Test]
        public void Verify_Accepts_A_Child_Override_Of_What_The_Parent_Can_Provide()
        {
            using var parent = new TestContainer(c =>
            {
                c.RegisterSingleton<Plain>();
                c.RegisterSingleton<NeedsPlain>();
            });
            using var child = new TestContainer(parent, c => c.RegisterSingleton<Plain, Decorated>());

            Assert.DoesNotThrow(child.Verify);
        }

        public class OwnedByParent : IDisposable
        {
            public bool Disposed;

            public void Dispose()
            {
                Disposed = true;
            }
        }

        public interface IOwned
        {
        }

        public class OwnedPart : IOwned, IDisposable
        {
            public bool Disposed;

            public void Dispose()
            {
                Disposed = true;
            }
        }

        public interface IListed
        {
        }

        public class ListedInParent : IListed
        {
        }

        public class ListedInChild : IListed
        {
        }

        public class HoldsListed
        {
            [Inject] public IReadOnlyList<IListed> all;
        }

        [Test]
        public void A_Child_Factory_Returning_A_Parent_Object_Leaves_It_To_The_Parent()
        {
            using var parent = new TestContainer(c => c.RegisterSingleton<OwnedByParent>());
            var child = new TestContainer(parent, c => c.RegisterSingleton<IDisposable>(() => parent.GetInstance<OwnedByParent>()));

            Assert.That(child.GetInstance<IDisposable>(), Is.SameAs(parent.GetInstance<OwnedByParent>()));
            child.Dispose();

            Assert.That(parent.GetInstance<OwnedByParent>().Disposed, Is.False);
        }

        [Test]
        public void A_Child_Factory_Still_Owns_What_It_Makes_Itself()
        {
            using var parent = new TestContainer(_ => { });
            var child = new TestContainer(parent, c => c.RegisterSingleton<IOwned>(() => new OwnedPart()));
            var made = (OwnedPart)child.GetInstance<IOwned>();

            child.Dispose();

            Assert.That(made.Disposed, Is.True);
        }

        [Test]
        public void A_Parent_Wave_After_The_Child_Install_Refills_The_Child_Lists()
        {
            // The child installs first; the parent's install registers its part afterwards.
            using var parent = new Installer(null, _ => { });
            using var child = new Installer(parent, c =>
            {
                c.RegisterSingleton<ListedInChild>();
                c.RegisterSingleton<HoldsListed>();
            });
            child.Install();
            parent.RegisterSingleton<ListedInParent>();

            parent.Install();

            Assert.That(child.GetInstance<HoldsListed>().all,
                Is.EqualTo(new object[] { parent.GetInstance<ListedInParent>(), child.GetInstance<ListedInChild>() }));
        }

        public interface IChildOnly
        {
        }

        public class ChildOnly : IChildOnly
        {
        }

        public class Copy
        {
            [Inject] public IChildOnly only;
        }

        public class ParentService
        {
            public ParentService(Copy copy)
            {
            }
        }

        [Test]
        public void A_Parent_Service_Taking_A_Child_Only_Service_Through_A_Copy_Is_Reported()
        {
            using var parent = new TestContainer(null, c => c.RegisterSingleton<ParentService>());

            using var child = new TestContainer(parent, c => c.RegisterSingleton<IChildOnly, ChildOnly>());

            var e = Assert.Throws<VerifyException>(child.Verify);

            Assert.That(e.Problems, Has.Count.EqualTo(1));
            Assert.That(e.Problems[0], Does.Contain("IChildOnly"));
        }

        public interface ILatePart
        {
        }

        public class LatePart : ILatePart
        {
        }

        public class LatePartHolder
        {
            public readonly IReadOnlyList<ILatePart> Parts;

            public LatePartHolder(IReadOnlyList<ILatePart> parts)
            {
                Parts = parts;
            }
        }

        // Registers a service in its Init, so the install needs a second wave.
        public class LatePartMaker : IDependency
        {
            private readonly Container _container;

            public LatePartMaker(Container container)
            {
                _container = container;
            }

            public void Init()
            {
                _container.RegisterSingleton<LatePart>();
            }

            public void Setup()
            {
            }
        }

        [Test, Timeout(10000)]
        public void A_Grandchild_List_Is_Refilled_When_The_Child_Between_Has_Not_Installed()
        {
            using var root = new Installer(null, c =>
            {
                c.RegisterSingleton(() => new LatePartMaker(c));
            });
            using var child = new Installer(root, _ => { });
            using var grandchild = new Installer(child, c =>
            {
                c.RegisterSingleton<LatePartHolder>();
            });
            grandchild.Install();
            var holder = grandchild.GetInstance<LatePartHolder>();

            root.Install();

            Assert.That(holder.Parts.OfType<LatePart>().Count(), Is.EqualTo(1));
        }
    }
}
