namespace Artmann.Ioc.Tests
{
    // The IReadOnlyList<T> a container injects: every registered service that is a T.
    public class ListTests
    {
        private sealed class TestContainer : Container
        {
            private readonly Action<TestContainer> _register;

            public TestContainer(Action<TestContainer> register)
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

        public class PartA : IPart, IDependency
        {
            public void Init()
            {
            }

            public void Setup()
            {
            }
        }

        public class PartB : IPart
        {
        }

        public class Unrelated
        {
        }

        public class Transient : IPart
        {
        }

        public class Member
        {
            [Inject] public IReadOnlyList<IPart> Parts;
        }

        public class ByConstructor
        {
            public readonly IReadOnlyList<IPart> Parts;

            public ByConstructor(IReadOnlyList<IPart> parts)
            {
                Parts = parts;
            }
        }

        // Records what its list held in Init and Setup.
        public class Watcher : IDependency
        {
            [Inject] public IReadOnlyList<IPart> Parts;
            public int InInit = -1;
            public int InSetup = -1;

            public void Init()
            {
                InInit = Parts.Count;
            }

            public void Setup()
            {
                InSetup = Parts.Count;
            }
        }

        // A part whose list includes itself.
        public class SelfListing : IPart, IDependency
        {
            [Inject] public IReadOnlyList<IPart> Parts;

            public void Init()
            {
            }

            public void Setup()
            {
            }
        }

        public class NeedsSelfListing
        {
            public NeedsSelfListing(SelfListing listing)
            {
            }
        }

        // Lists a part that needs it: would be a cycle if lists were dependencies.
        public class ListsItsHolder : IPart
        {
            public readonly IReadOnlyList<IPart> Parts;

            public ListsItsHolder(IReadOnlyList<IPart> parts)
            {
                Parts = parts;
            }
        }

        public class NeedsListsItsHolder : IPart
        {
            public NeedsListsItsHolder(ListsItsHolder holder)
            {
            }
        }

        // Registers a late service in its Init.
        public class Late : IPart, IDependency
        {
            [Inject] public Container Container;
            public int InSetup = -1;
            [Inject] public IReadOnlyList<IPart> Parts;

            public void Init()
            {
                Container.RegisterSingleton<PartB>();
            }

            public void Setup()
            {
                InSetup = Parts.Count;
            }
        }

        private static TestContainer Installed(Action<TestContainer> register)
        {
            var container = new TestContainer(register);
            container.Install();
            return container;
        }

        [Test]
        public void Members_And_Constructors_Share_One_List()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<Member>();
                c.RegisterSingleton<ByConstructor>();
            });

            var member = container.GetInstance<Member>();
            var constructed = container.GetInstance<ByConstructor>();

            Assert.That(member.Parts, Is.SameAs(constructed.Parts));
            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Is.SameAs(member.Parts));
        }

        [Test]
        public void A_List_Is_One_Object_Per_Element_Type()
        {
            using var container = Installed(c => c.RegisterSingleton<PartA>());

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Is.Not.SameAs(container.GetInstance<IReadOnlyList<PartA>>()));
        }

        [Test]
        public void A_List_Holds_The_Registered_Services_That_Are_A_T_In_Registration_Order()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartB>();
                c.RegisterSingleton<Unrelated>();
                c.RegisterSingleton<PartA>();
            });

            var list = container.GetInstance<IReadOnlyList<IPart>>();

            Assert.That(list.Select(part => part.GetType()), Is.EqualTo(new[] { typeof(PartB), typeof(PartA) }));
        }

        [Test]
        public void An_Alias_Of_The_Same_Instance_Is_Listed_Once()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<IPart>(() => c.GetInstance<PartA>());
            });

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Has.Count.EqualTo(1));
        }

        [Test]
        public void Unregistered_And_Transient_Classes_Are_Not_Listed()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterTransient<Transient>();
                c.RegisterSingleton<ByConstructor>();
            });

            container.GetInstance<Transient>();
            container.Create<ByConstructor>();

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>().Select(part => part.GetType()), Is.EqualTo(new[] { typeof(PartA) }));
        }

        [Test]
        public void A_List_Is_Empty_Before_The_Install_Fills_It()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<PartA>());

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Is.Empty);
        }

        [Test]
        public void A_List_Holds_Every_Service_Of_The_Wave_In_Init_And_Setup()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<Watcher>();
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<PartB>();
            });

            var watcher = container.GetInstance<Watcher>();

            Assert.That(watcher.InInit, Is.EqualTo(2));
            Assert.That(watcher.InSetup, Is.EqualTo(2));
        }

        [Test]
        public void A_Later_Wave_Adds_To_The_List()
        {
            using var container = Installed(c => c.RegisterSingleton<Late>());

            // Its Setup runs in the wave that registered PartB, before PartB's own wave.
            Assert.That(container.GetInstance<Late>().InSetup, Is.EqualTo(1));
            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Has.Count.EqualTo(2));
        }

        [Test]
        public void A_List_First_Asked_For_After_The_Install_Is_Filled_When_Made()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterSingleton<PartB>();
            });

            Assert.That(container.GetInstance<IReadOnlyList<PartA>>(), Has.Count.EqualTo(1));
            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Has.Count.EqualTo(2));
        }

        [Test]
        public void A_List_Is_Not_A_Dependency_So_A_Service_Listing_Itself_Is_No_Cycle()
        {
            using var container = Installed(c => c.RegisterSingleton<SelfListing>());

            var part = container.GetInstance<SelfListing>();

            Assert.That(part.Parts, Is.EqualTo(new[] { part }));
        }

        [Test]
        public void A_List_Including_A_Service_That_Needs_The_Holder_Is_No_Cycle()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<ListsItsHolder>();
                c.RegisterSingleton<NeedsListsItsHolder>();
            });

            Assert.That(container.GetInstance<ListsItsHolder>().Parts, Has.Count.EqualTo(2));
        }

        [Test]
        public void Asking_For_A_List_Builds_Nothing()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Throws>());

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Is.Empty);
        }

        public class Throws : IPart
        {
            public Throws()
            {
                throw new InvalidOperationException("built");
            }
        }

        [Test]
        public void A_List_Does_Not_Change_The_Init_Order()
        {
            using var container = Installed(c =>
            {
                c.RegisterSingleton<SelfListing>();
                c.RegisterSingleton<PartA>();
            });

            Assert.That(container.InitOrder.Select(d => d.GetType()), Is.EqualTo(new[] { typeof(SelfListing), typeof(PartA) }));
        }

        [Test]
        public void Only_IReadOnlyList_Is_Injected()
        {
            using var container = Installed(c => c.RegisterSingleton<PartA>());

            Assert.Throws<InvalidOperationException>(() => container.GetInstance<List<IPart>>());
            Assert.Throws<InvalidOperationException>(() => container.GetInstance<IEnumerable<IPart>>());
            Assert.Throws<InvalidOperationException>(() => container.GetInstance<IPart[]>());
        }

        [Test]
        public void A_Registration_For_The_List_Wins()
        {
            var own = new List<IPart>();
            using var container = Installed(c =>
            {
                c.RegisterSingleton<PartA>();
                c.RegisterInstance<IReadOnlyList<IPart>>(own);
            });

            Assert.That(container.GetInstance<IReadOnlyList<IPart>>(), Is.SameAs(own));
        }

        [Test]
        public void A_Disposed_Container_Refuses_A_List()
        {
            var container = Installed(c => c.RegisterSingleton<PartA>());
            container.Dispose();

            Assert.Throws<ObjectDisposedException>(() => container.GetInstance<IReadOnlyList<IPart>>());
        }

        public class ListHolder
        {
            public ListHolder(IReadOnlyList<IPart> parts)
            {
                Parts = parts;
            }

            public IReadOnlyList<IPart> Parts { get; }
        }

        // Makes a list holder in its Init, after the wave's lists were filled.
        public class MakesListInInit : IDependency
        {
            [Inject] private readonly Container _container;

            public ListHolder Made;

            public void Init()
            {
                Made = _container.Create<ListHolder>();
            }

            public void Setup()
            {
            }
        }

        public class ListPart : IPart
        {
        }

        [Test]
        public void A_List_First_Asked_For_During_Init_Is_Filled_When_Made()
        {
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<ListPart>();
                c.RegisterSingleton<MakesListInInit>();
            });

            container.Install();

            Assert.That(container.GetInstance<MakesListInInit>().Made.Parts, Is.EqualTo(new[] { container.GetInstance<ListPart>() }));
        }

        [Test]
        public void A_Singleton_Registered_After_The_Install_Can_Take_A_List()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<PartB>());
            container.Install();

            container.RegisterSingleton<ListHolder>();

            Assert.That(container.GetInstance<ListHolder>().Parts.Count, Is.EqualTo(1));
        }

        [Test]
        public void A_List_Made_After_The_Install_Holds_Only_Services_Already_Built()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<PartB>());
            container.Install();
            container.RegisterSingleton<ListPart>();

            var holder = container.Create<ListHolder>();

            Assert.That(holder.Parts.OfType<ListPart>(), Is.Empty);
        }
    }
}
