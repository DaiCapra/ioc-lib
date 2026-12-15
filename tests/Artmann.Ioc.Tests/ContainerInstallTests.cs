
using Artmann.Ioc;

namespace Artmann.Ioc.Tests
{
    // What Container.Install does with registered and auto-registered classes.
    public class ContainerInstallTests
    {
        private sealed class TestContainer : Container
        {
            private readonly Action<TestContainer> _register;

            public readonly Tracker Tracker = new();

            public TestContainer(Action<TestContainer> register)
            {
                _register = register;
            }

            // As an installer does.
            protected override void Setup()
            {
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                RegisterInstance(Tracker);
                _register(this);
            }
        }

        // Every helper created, in creation order.
        private sealed class Tracker
        {
            public readonly List<object> Created = new();
        }

        private sealed class Service : IDependency
        {
            public readonly List<string> Calls = new();

            public void Init()
            {
                Calls.Add("Init");
            }

            public void Setup()
            {
                Calls.Add("Setup");
            }
        }

        private sealed class DependencyHelper : IDependency
        {
            public int Inits;
            public int Setups;

            public DependencyHelper(Tracker tracker)
            {
                tracker.Created.Add(this);
            }

            public void Init()
            {
                Inits++;
            }

            public void Setup()
            {
                Setups++;
            }
        }

        private sealed class DependencyConsumer : IDependency
        {
            [Inject] private readonly Container _container;

            public DependencyHelper Helper;

            public void Init()
            {
                Helper = _container.GetInstance<DependencyHelper>();
            }

            public void Setup()
            {
            }
        }

        // A role an installer looks services up by, as a game's tick list does.
        private interface IListed
        {
        }

        private sealed class ListedHelper : IListed
        {
            public ListedHelper(Tracker tracker)
            {
                tracker.Created.Add(this);
            }
        }

        private sealed class ListedConsumer : IDependency
        {
            [Inject] private readonly Container _container;

            public ListedHelper Helper;

            public void Init()
            {
                Helper = _container.GetInstance<ListedHelper>();
            }

            public void Setup()
            {
            }
        }

        [Test]
        public void Registered_Dependency_Gets_Init_Then_Setup_Once()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Service>());

            container.Install();

            Assert.That(container.GetInstance<Service>().Calls, Is.EqualTo(new[] { "Init", "Setup" }));
        }

        [Test]
        public void Unregistered_Dependency_During_Init_Is_Created_Once_And_Not_Initialized()
        {
            // Only the consumer's own helper is created; the install doesn't resolve it again, and gives it no Init.
            using var container = new TestContainer(c => c.RegisterSingleton<DependencyConsumer>());

            container.Install();

            var consumer = container.GetInstance<DependencyConsumer>();
            var helpers = container.Tracker.Created.Cast<DependencyHelper>().ToList();

            Assert.That(consumer.Helper, Is.Not.Null);
            Assert.That(helpers, Is.EqualTo(new[] { consumer.Helper }), "helpers created");
            Assert.That(consumer.Helper.Inits, Is.EqualTo(0));
            Assert.That(consumer.Helper.Setups, Is.EqualTo(0));
        }

        [Test]
        public void Unregistered_Listed_Role_During_Init_Is_Not_Listed()
        {
            // The helper is the consumer's own and appears in no list.
            using var container = new TestContainer(c => c.RegisterSingleton<ListedConsumer>());

            container.Install();

            var consumer = container.GetInstance<ListedConsumer>();

            Assert.That(consumer.Helper, Is.Not.Null);
            Assert.That(container.Tracker.Created, Is.EqualTo(new[] { consumer.Helper }));
            Assert.That(container.GetInstancesOf<IListed>().OfType<ListedHelper>(), Is.Empty);
        }
    }
}
