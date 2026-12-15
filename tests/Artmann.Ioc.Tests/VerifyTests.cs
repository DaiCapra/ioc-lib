namespace Artmann.Ioc.Tests
{
    // Container.Verify: what the registrations need, checked without making anything.
    public class VerifyTests
    {
        private sealed class TestContainer : Container
        {
            private readonly Action<TestContainer> _register;

            public int Setups;

            public TestContainer(Action<TestContainer> register)
            {
                _register = register;
            }

            protected override void Setup()
            {
                Setups++;
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                _register(this);
            }
        }

        public interface IMissing
        {
        }

        public class Dep : IDependency
        {
            public void Init()
            {
            }

            public void Setup()
            {
            }
        }

        public class Plain
        {
        }

        public class InjectA
        {
            [Inject] public Dep d;
        }

        public class InjectB
        {
            [Inject] public Dep D { get; set; }
        }

        public class ConstructorA
        {
            public ConstructorA(Dep d)
            {
            }
        }

        public class PlainA
        {
            [Inject] public Plain p;
        }

        public class PlainB
        {
            [Inject] public Plain p;
        }

        public class NeedsMissing
        {
            public NeedsMissing(IMissing missing)
            {
            }
        }

        public class InjectsMissing
        {
            [Inject] public IMissing missing;
        }

        public class Throws
        {
            public Throws()
            {
                throw new FormatException("made");
            }
        }

        public class TwoConstructors
        {
            public TwoConstructors()
            {
            }

            public TwoConstructors(Plain plain)
            {
            }
        }

        public class NeedsTwoConstructors
        {
            public NeedsTwoConstructors(TwoConstructors two)
            {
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
            [Inject] public CycleA a;
        }

        public class Disposable : IDisposable
        {
            public void Dispose()
            {
            }
        }

        public class HoldsDisposable
        {
            [Inject] public Disposable disposable;
        }

        public interface IService
        {
        }

        public class Service : IService
        {
        }

        public class Decorator : IService
        {
            public Decorator(IService inner, IMissing missing)
            {
            }
        }

        public class FineDecorator : IService
        {
            public FineDecorator(IService inner)
            {
            }
        }

        public class Base
        {
            [Inject] public Self self;
        }

        public class Self : Base
        {
        }

        private static List<string> Problems(Action<TestContainer> register)
        {
            using var container = new TestContainer(register);
            try
            {
                container.Verify();
                return [];
            }
            catch (VerifyException error)
            {
                return error.Problems.ToList();
            }
        }

        public interface IDecoratedService
        {
        }

        public class DecoratedService : IDecoratedService
        {
        }

        public class PlainDecorator : Plain
        {
            public PlainDecorator(Plain inner, IMissing missing)
            {
            }
        }

        public class HoldsPlain
        {
            [Inject] public Plain plain;
        }

        public class ServiceDecorator : IDecoratedService
        {
            public ServiceDecorator(IDecoratedService inner, IMissing missing)
            {
            }
        }

        public class TransientWithDep
        {
            [Inject] public Dep dep;
        }

        public class HoldsTransientA
        {
            [Inject] public TransientWithDep t;
        }

        public class HoldsTransientB
        {
            [Inject] public TransientWithDep t;
        }

        public class VirtualHolderBase
        {
            [Inject] public virtual Dep D { get; set; }
        }

        public class VirtualDerivedHolder : VirtualHolderBase
        {
            [Inject]
            public override Dep D { get; set; }
        }

        [Test]
        public void Sound_Registrations_Pass()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton<Dep>();
                c.RegisterSingleton<InjectA>();
                c.RegisterSingleton<InjectB>();
                c.RegisterSingleton<PlainA>();
            }), Is.Empty);
        }

        [Test]
        public void Verify_Makes_Nothing()
        {
            Assert.That(Problems(c => c.RegisterSingleton<Throws>()), Is.Empty);
        }

        [Test]
        public void Verify_Runs_The_Installer_Registrations_Once_Before_An_Install()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Dep>());

            container.Verify();
            container.Install();

            Assert.That(container.Setups, Is.EqualTo(1));
            Assert.That(container.InitOrder, Has.Count.EqualTo(1));
        }

        [Test]
        public void A_Constructor_Parameter_Nothing_Registers_Is_Reported()
        {
            var problems = Problems(c => c.RegisterSingleton<NeedsMissing>());

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("NeedsMissing").And.Contain("IMissing"));
        }

        [Test]
        public void An_Inject_Member_Nothing_Registers_Is_Reported()
        {
            var problems = Problems(c => c.RegisterSingleton<InjectsMissing>());

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("InjectsMissing.missing").And.Contain("IMissing"));
        }

        [Test]
        public void A_Class_Without_One_Public_Constructor_Is_Reported()
        {
            var problems = Problems(c => c.RegisterSingleton<TwoConstructors>());

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("TwoConstructors"));
        }

        [Test]
        public void An_Unregistered_Class_Without_One_Public_Constructor_Is_Reported()
        {
            var problems = Problems(c => c.RegisterSingleton<NeedsTwoConstructors>());

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("TwoConstructors"));
        }

        [Test]
        public void A_Cycle_Through_Constructor_And_Member_Is_Reported_Once_With_Its_Chain()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<CycleA>();
                c.RegisterSingleton<CycleB>();
            });

            Assert.That(problems, Is.EqualTo(new[] { "Dependency cycle: CycleA -> CycleB -> CycleA" }));
        }

        [Test]
        public void A_Member_Of_The_Class_Own_Type_Is_No_Cycle()
        {
            Assert.That(Problems(c => c.RegisterSingleton<Self>()), Is.Empty);
        }

        [Test]
        public void Every_Problem_Is_Reported_At_Once()
        {
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<NeedsMissing>();
                c.RegisterSingleton<TwoConstructors>();
            });

            var error = Assert.Throws<VerifyException>(() => container.Verify());

            Assert.That(error.Problems, Has.Count.EqualTo(2));
            Assert.That(error.Message, Does.Contain("NeedsMissing").And.Contain("TwoConstructors"));
        }

        [Test]
        public void Two_Inject_Holders_Of_An_Unregistered_Dependency_Are_Reported()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<InjectA>();
                c.RegisterSingleton<InjectB>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("Dep").And.Contain("InjectA.d").And.Contain("InjectB.D"));
        }

        [Test]
        public void Constructor_Parameters_Count_As_Holders()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<ConstructorA>();
                c.RegisterSingleton<InjectA>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("ConstructorA's constructor"));
        }

        [Test]
        public void One_Holder_Reports_Nothing()
        {
            Assert.That(Problems(c => c.RegisterSingleton<InjectA>()), Is.Empty);
        }

        [Test]
        public void Transient_Reports_Nothing()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterTransient<Dep>();
                c.RegisterSingleton<InjectA>();
                c.RegisterSingleton<InjectB>();
            }), Is.Empty);
        }

        [Test]
        public void Register_Singleton_With_A_Factory_Lambda_Reports_Nothing()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton(() => new Dep());
                c.RegisterSingleton<InjectA>();
                c.RegisterSingleton<InjectB>();
            }), Is.Empty);
        }

        [Test]
        public void A_Class_Registered_Only_Behind_An_Interface_Still_Gives_Its_Holders_Copies()
        {
            // The holders ask for Dep, not IDependency, so each gets a copy of its own.
            var problems = Problems(c =>
            {
                c.RegisterSingleton<IDependency, Dep>();
                c.RegisterSingleton<InjectA>();
                c.RegisterSingleton<InjectB>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
        }

        [Test]
        public void A_Class_That_Is_Not_A_Dependency_Reports_Nothing()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton<PlainA>();
                c.RegisterSingleton<PlainB>();
            }), Is.Empty);
        }

        [Test]
        public void An_Unregistered_Disposable_Is_Reported()
        {
            var problems = Problems(c => c.RegisterSingleton<HoldsDisposable>());

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("Disposable").And.Contain("HoldsDisposable.disposable"));
        }

        [Test]
        public void A_Registered_Or_Transient_Disposable_Reports_Nothing()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton<Disposable>();
                c.RegisterSingleton<HoldsDisposable>();
            }), Is.Empty);
            Assert.That(Problems(c =>
            {
                c.RegisterTransient<Disposable>();
                c.RegisterSingleton<HoldsDisposable>();
            }), Is.Empty);
        }

        [Test]
        public void A_Decorator_Is_Checked_Apart_From_What_It_Decorates()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<IService, Service>();
                c.RegisterDecorator<IService, Decorator>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("Decorator's constructor").And.Contain("IMissing"));
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton<IService, Service>();
                c.RegisterDecorator<IService, FineDecorator>();
            }), Is.Empty);
        }

        [Test]
        public void A_Registered_Instance_Has_Its_Members_Checked()
        {
            var problems = Problems(c => c.RegisterInstance(new InjectsMissing()));

            Assert.That(problems, Has.Count.EqualTo(1));
        }

        [Test]
        public void A_Factory_Object_Has_Its_Members_Checked_But_Not_What_It_Is_Made_From()
        {
            Assert.That(Problems(c => c.RegisterSingleton(() => new InjectsMissing())), Has.Count.EqualTo(1));
            Assert.That(Problems(c => c.RegisterSingleton(() => new NeedsMissing(null))), Is.Empty);
        }

        public class NeedsList
        {
            public NeedsList(IReadOnlyList<IMissing> all)
            {
            }

            [Inject] public IReadOnlyList<Plain> plains;
        }

        [Test]
        public void An_Injected_List_Needs_Nothing_Registered()
        {
            Assert.That(Problems(c => c.RegisterSingleton<NeedsList>()), Is.Empty);
        }

        [Test]
        public void An_Injected_List_Of_A_Missing_Service_Is_Not_Walked_Into_A_Cycle()
        {
            Assert.That(Problems(c =>
            {
                c.RegisterSingleton<NeedsList>();
                c.RegisterSingleton<Dep>();
            }), Is.Empty);
        }

        public class GetterOnly
        {
            [Inject] public Dep Dep { get; }
        }

        public class CopyHolder
        {
            [Inject] public Dep dep;
        }

        public class HoldsCopyHolderA
        {
            [Inject] public CopyHolder holder;
        }

        public class HoldsCopyHolderB
        {
            [Inject] public CopyHolder holder;
        }

        [Test]
        public void An_Inject_Property_Without_A_Setter_Is_Reported()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<Dep>();
                c.RegisterSingleton<GetterOnly>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("GetterOnly.Dep").And.Contain("no setter"));
        }

        [Test]
        public void Each_Copy_Of_A_Class_Counts_The_Copies_It_Makes()
        {
            // Two holders each get a CopyHolder, and each CopyHolder its own Dep: two copies of an IDependency.
            var problems = Problems(c =>
            {
                c.RegisterSingleton<HoldsCopyHolderA>();
                c.RegisterSingleton<HoldsCopyHolderB>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.StartWith("Dep is not registered, so 2 holders"));
        }

        [Test]
        public void A_Decorator_Of_An_Unregistered_Class_Is_Checked()
        {
            // Resolving Plain builds it once, decorated, and the decorator needs IMissing.
            var problems = Problems(c =>
            {
                c.RegisterDecorator<Plain, PlainDecorator>();
                c.RegisterSingleton<HoldsPlain>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("PlainDecorator").And.Contain("IMissing"));
        }

        [Test]
        public void A_Decorator_Of_A_Registered_Transient_Is_Checked()
        {
            var problems = Problems(c =>
            {
                c.RegisterTransient<Plain>();
                c.RegisterDecorator<Plain, PlainDecorator>();
                c.RegisterSingleton<HoldsPlain>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("PlainDecorator").And.Contain("IMissing"));
        }

        [Test]
        public void A_Decorator_Of_A_Factory_Registered_Behind_An_Interface_Is_Checked()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<IDecoratedService>(() => new DecoratedService());
                c.RegisterDecorator<IDecoratedService, ServiceDecorator>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.Contain("ServiceDecorator").And.Contain("IMissing"));
        }

        [Test]
        public void An_Unregistered_Dependency_Inside_A_Transient_Made_For_Two_Holders_Is_Reported()
        {
            // Each holder gets its own TransientWithDep, and each of those its own Dep.
            var problems = Problems(c =>
            {
                c.RegisterTransient<TransientWithDep>();
                c.RegisterSingleton<HoldsTransientA>();
                c.RegisterSingleton<HoldsTransientB>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
            Assert.That(problems[0], Does.StartWith("Dep is not registered"));
        }

        [Test]
        public void An_Overridden_Inject_Property_Is_One_Holder()
        {
            var problems = Problems(c =>
            {
                c.RegisterInstance(new VirtualDerivedHolder());
            });

            Assert.That(problems, Is.Empty);
        }

        public class Other
        {
        }

        // A base with a setter nobody outside can see.
        public class PrivateSetBase
        {
            [Inject] public Plain P { get; private set; }
        }

        public class PrivateSetDerived : PrivateSetBase
        {
        }

        // A base with a setter, overridden for its getter only.
        public class GetterOverrideBase
        {
            private Plain _p;

            [Inject]
            public virtual Plain P
            {
                get => _p;
                set => _p = value;
            }
        }

        public class GetterOverrideDerived : GetterOverrideBase
        {
            public override Plain P => base.P;
        }

        public static readonly List<string> Made = [];

        public class MadeA
        {
            public MadeA()
            {
                Made.Add("A");
            }
        }

        public class MadeB
        {
            public MadeB()
            {
                Made.Add("B");
            }
        }

        public class MadeC
        {
            public MadeC()
            {
                Made.Add("C");
            }
        }

        public class FieldOrderBase
        {
            [Inject] private MadeB first;
            [Inject] public MadeC second;
        }

        public class FieldOrderDerived : FieldOrderBase
        {
            [Inject] private MadeA own;
        }


        public interface IFirst
        {
        }

        public interface ISecond
        {
        }

        public class Both : IFirst, ISecond
        {
            public Both()
            {
            }

            public Both(Plain plain)
            {
            }
        }

        [Test]
        public void A_Base_Property_With_A_Private_Setter_Is_Filled_On_A_Derived_Instance()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Plain>());
            var instance = new PrivateSetDerived();

            container.Inject(instance);

            Assert.That(instance.P, Is.Not.Null);
        }

        [Test]
        public void A_Base_Property_With_A_Private_Setter_Is_Not_Reported_By_Verify()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<Plain>();
                c.RegisterSingleton<PrivateSetDerived>();
            });

            Assert.That(problems, Is.Empty);
        }

        [Test]
        public void A_Getter_Only_Override_Of_An_Inject_Property_With_A_Setter_Is_Filled()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Plain>());
            var instance = new GetterOverrideDerived();

            container.Inject(instance);

            Assert.That(instance.P, Is.Not.Null);
        }

        [Test]
        public void A_Getter_Only_Override_Of_An_Inject_Property_With_A_Setter_Is_Not_Reported_By_Verify()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<Plain>();
                c.RegisterSingleton<GetterOverrideDerived>();
            });

            Assert.That(problems, Is.Empty);
        }

        [Test]
        public void Fields_Are_Found_From_The_Class_Up_To_Its_Bases_In_Declaration_Order()
        {
            Made.Clear();
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<MadeA>();
                c.RegisterSingleton<MadeB>();
                c.RegisterSingleton<MadeC>();
            });

            container.Inject(new FieldOrderDerived());

            Assert.That(Made, Is.EqualTo(new[] { "A", "B", "C" }));
        }

        [Test]
        public void A_Class_Two_Services_Are_Made_From_Reports_Its_Constructor_Error_Once()
        {
            var problems = Problems(c =>
            {
                c.RegisterSingleton<IFirst, Both>();
                c.RegisterSingleton<ISecond, Both>();
            });

            Assert.That(problems, Has.Count.EqualTo(1));
        }
    }
}
