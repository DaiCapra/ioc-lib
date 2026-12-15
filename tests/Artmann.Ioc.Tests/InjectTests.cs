namespace Artmann.Ioc.Tests
{
    // How a Container fills [Inject] members: of objects it makes, of objects made by hand, and with given objects.
    public class InjectTests
    {
        private sealed class TestContainer : Container
        {
            public TestContainer()
            {
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                RegisterSingleton<Service>();
            }
        }

        public class Service
        {
        }

        public class Alice
        {
            [Inject] public readonly Service service;

            [Inject] private readonly Service _private;

            public Service Private => _private;
        }

        public class Bob : Alice
        {
        }

        public class WithProperty
        {
            [Inject] public Service Service { get; private set; }
        }

        public class BaseWithPrivateField
        {
            [Inject] private readonly Service _service;

            public Service BaseService => _service;
        }

        public class DerivedWithShadowedPrivateField : BaseWithPrivateField
        {
            [Inject] private readonly Service _service;

            public Service DerivedService => _service;
        }

        public class Maker
        {
        }

        public class Made
        {
            [Inject] public readonly Maker maker;
            [Inject] public readonly Service service;
        }

        public class Other
        {
        }

        public class Both
        {
            public readonly Maker maker;
            [Inject] public readonly Other other;
            [Inject] public readonly Service service;

            public Both(Maker maker)
            {
                this.maker = maker;
            }
        }

        public class NeedsMaker
        {
            [Inject] public readonly Maker maker;
        }

        public class InjectsNeedsMaker
        {
            [Inject] public readonly Maker maker;
            [Inject] public readonly NeedsMaker nested;
        }

        // A base class that injects a service which derives from that same base.
        public class Base
        {
            [Inject] public readonly SelfService self;
        }

        public class SelfService : Base
        {
        }

        public class UsesSelf : Base
        {
        }

        // Each first and second record the order their members were made in.
        public class Order
        {
            public readonly List<string> Made = [];
        }

        public abstract class Recorded
        {
            protected Recorded(Order order)
            {
                order.Made.Add(GetType().Name);
            }
        }

        public sealed class BaseField(Order order) : Recorded(order);

        public sealed class BaseProperty(Order order) : Recorded(order);

        public sealed class DerivedField(Order order) : Recorded(order);

        public sealed class DerivedProperty(Order order) : Recorded(order);

        public class OrderBase
        {
            [Inject] public BaseProperty BaseProperty { get; set; }
            [Inject] public readonly BaseField baseField;
        }

        public class OrderDerived : OrderBase
        {
            [Inject] public DerivedProperty DerivedProperty { get; set; }
            [Inject] public readonly DerivedField derivedField;
        }

        [Test]
        public void Given_Object_Fills_The_Member_It_Fits()
        {
            using var container = new TestContainer();
            var maker = new Maker();
            var made = new Made();

            container.Inject(made, maker);

            Assert.That(made.maker, Is.SameAs(maker));
            Assert.That(made.service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Inject_With_A_Given_Object_Nothing_Takes_Leaves_It()
        {
            using var container = new TestContainer();
            var made = new Made();

            container.Inject(made, new Other());

            Assert.That(made.maker, Is.Not.Null);
        }

        [Test]
        public void Create_With_A_Given_Object_Fills_The_Inject_Member_It_Fits()
        {
            using var container = new TestContainer();
            var maker = new Maker();

            var made = container.Create<Made>(maker);

            Assert.That(made.maker, Is.SameAs(maker));
            Assert.That(made.service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Create_With_Given_Objects_Fills_Constructor_And_Inject_Members()
        {
            using var container = new TestContainer();
            var maker = new Maker();
            var other = new Other();

            var made = container.Create<Both>(other, maker);

            Assert.That(made.maker, Is.SameAs(maker));
            Assert.That(made.other, Is.SameAs(other));
            Assert.That(made.service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Create_With_Given_Objects_Does_Not_Leak_Them_Into_Services_Made_While_Filling()
        {
            using var container = new TestContainer();
            var maker = new Maker();

            var made = container.Create<InjectsNeedsMaker>(maker);

            Assert.That(made.maker, Is.SameAs(maker));
            Assert.That(made.nested.maker, Is.Not.SameAs(maker));
        }

        [Test]
        public void Create_With_A_Given_Object_Nothing_Takes_Throws_On_A_Container()
        {
            using var container = new TestContainer();

            var error = Assert.Throws<InvalidOperationException>(() => container.Create<Both>(new Maker(), new Other(), new Alice()));

            Assert.That(error.Message, Does.Contain("Both"));
            Assert.That(error.Message, Does.Contain("Alice"));
        }

        [Test]
        public void Create_With_Given_Objects_Runs_Each_Initializer_Once_On_A_Container()
        {
            using var container = new TestContainer();
            var runs = 0;
            container.RegisterInitializer<Both>(_ => runs++);

            container.Create<Both>(new Maker(), new Other());

            Assert.That(runs, Is.EqualTo(1));
        }

        [Test]
        public void Create_Without_Given_Objects_Still_Fills_Inject_Members_From_The_Container()
        {
            using var container = new TestContainer();

            var made = container.Create<Made>();

            Assert.That(made.service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Without_A_Given_Object_The_Container_Fills_The_Member()
        {
            using var container = new TestContainer();
            var made = new Made();

            container.Inject(made);

            Assert.That(made.maker, Is.Not.Null);
            Assert.That(made.service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Inject_Of_Null_Does_Nothing()
        {
            using var container = new TestContainer();

            Assert.DoesNotThrow(() => container.Inject(null));
            Assert.DoesNotThrow(() => container.Inject(null, new Maker()));
        }

        [Test]
        public void Can_Inject_Public_And_Private_Fields()
        {
            using var container = new TestContainer();
            var alice = new Alice();

            container.Inject(alice);

            Assert.That(alice.service, Is.SameAs(container.GetInstance<Service>()));
            Assert.That(alice.Private, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Can_Inject_A_Base_Class_Private_Field_Into_A_Sub_Class()
        {
            using var container = new TestContainer();
            var bob = new Bob();

            container.Inject(bob);

            Assert.That(bob.service, Is.Not.Null);
            Assert.That(bob.Private, Is.Not.Null);
        }

        [Test]
        public void Can_Inject_Shadowed_Private_Fields()
        {
            // Base and derived private fields of the same name are both filled.
            using var container = new TestContainer();
            var derived = new DerivedWithShadowedPrivateField();

            container.Inject(derived);

            Assert.That(derived.BaseService, Is.Not.Null);
            Assert.That(derived.DerivedService, Is.SameAs(derived.BaseService));
        }

        [Test]
        public void Can_Inject_A_Property()
        {
            using var container = new TestContainer();
            var made = new WithProperty();

            container.Inject(made);

            Assert.That(made.Service, Is.SameAs(container.GetInstance<Service>()));
        }

        [Test]
        public void Members_Of_The_Class_Own_Type_Stay_Empty()
        {
            // SelfService inherits a member of its own type: filling it would be a cycle.
            using var container = new TestContainer();
            container.RegisterSingleton<SelfService>();

            var self = container.GetInstance<SelfService>();
            var user = container.Create<UsesSelf>();

            Assert.That(self.self, Is.Null);
            Assert.That(user.self, Is.SameAs(self));
        }

        [Test]
        public void Members_Are_Filled_Fields_First_Then_Properties_Each_From_The_Class_Up_To_Its_Bases()
        {
            // The order members are filled in is the order their services are built in, which decides Init order.
            using var container = new TestContainer();
            var order = new Order();
            container.RegisterInstance(order);

            container.Create<OrderDerived>();

            Assert.That(order.Made, Is.EqualTo(new[] { "DerivedField", "BaseField", "DerivedProperty", "BaseProperty" }));
        }

        [Test]
        public void Members_Are_Filled_Before_Later_Initializers_Run()
        {
            using var container = new TestContainer();
            Service seen = null;
            container.RegisterInitializer<Made>(made => seen = made.service);

            container.Create<Made>();

            Assert.That(seen, Is.SameAs(container.GetInstance<Service>()));
        }

        public class NoSetter
        {
            [Inject] public Service Service { get; }
        }

        [Test]
        public void An_Inject_Property_Without_A_Setter_Throws_Naming_It()
        {
            using var container = new TestContainer();

            var error = Assert.Throws<InvalidOperationException>(() => container.Create<NoSetter>());

            Assert.That(error.Message, Does.Contain("NoSetter.Service").And.Contain("no setter"));
        }

        public class VirtualBase
        {
            public int Sets;

            private Service _service;

            [Inject]
            public virtual Service P
            {
                get => _service;
                set
                {
                    Sets++;
                    _service = value;
                }
            }
        }

        public class VirtualDerived : VirtualBase
        {
            [Inject]
            public override Service P
            {
                get => base.P;
                set => base.P = value;
            }
        }

        [Test]
        public void An_Overridden_Inject_Property_Is_Filled_Once()
        {
            using var container = new TestContainer();
            var instance = new VirtualDerived();

            container.Inject(instance);

            Assert.That(instance.Sets, Is.EqualTo(1));
        }
    }
}
