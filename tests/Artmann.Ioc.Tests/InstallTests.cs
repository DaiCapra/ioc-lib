namespace Artmann.Ioc.Tests
{
    // The install's steps and hooks, and the edge cases of the resolver that no other test reaches.
    public class InstallTests
    {
        private sealed class Log
        {
            public readonly List<string> Entries = [];
        }

        private sealed class TestContainer : Container
        {
            private readonly Action<TestContainer> _register;

            public readonly Log Log = new();

            public TestContainer(Action<TestContainer> register)
            {
                _register = register;
            }

            protected override void Setup()
            {
                Log.Entries.Add("Setup registrations");
                RegisterInstance<Container>(this);
                RegisterInitializer<object>(InjectAttributes);
                RegisterInstance(Log);
                _register(this);
            }

            protected override void Installed()
            {
                Log.Entries.Add("Installed");
            }
        }

        private sealed class First : IDependency
        {
            private readonly Log _log;

            public First(Log log)
            {
                _log = log;
            }

            public void Init()
            {
                _log.Entries.Add("Init First");
            }

            public void Setup()
            {
                _log.Entries.Add("Setup First");
            }
        }

        private sealed class Second : IDependency
        {
            private readonly Log _log;

            public Second(Log log)
            {
                _log = log;
            }

            public void Init()
            {
                _log.Entries.Add("Init Second");
            }

            public void Setup()
            {
                _log.Entries.Add("Setup Second");
            }
        }

        // Registers Second during its Init.
        private sealed class Registrar : IDependency
        {
            [Inject] private readonly Container _container;

            public void Init()
            {
                _container.RegisterSingleton<Second>();
            }

            public void Setup()
            {
            }
        }

        private interface IRole
        {
        }

        private sealed class Role : IRole
        {
        }

        private sealed class Failing : IDisposable
        {
            public void Dispose()
            {
                throw new FormatException();
            }
        }

        private sealed class AlsoFailing : IDisposable
        {
            public void Dispose()
            {
                throw new FormatException();
            }
        }

        [Test]
        public void Install_Steps_Do_Nothing_Until_Walked()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<First>());

            var steps = container.InstallSteps();

            Assert.That(container.Log.Entries, Is.Empty);
            Assert.That(container.IsInstalled, Is.False);
            Assert.That(steps.Cast<object>().Count(), Is.GreaterThan(0));
            Assert.That(container.IsInstalled, Is.True);
        }

        [Test]
        public void Install_Steps_Init_And_Set_Up_A_Service_A_Step()
        {
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<First>();
                c.RegisterSingleton<Second>();
            });
            var seen = new List<int>();

            foreach (var _ in container.InstallSteps())
            {
                seen.Add(container.Log.Entries.Count(entry => entry.EndsWith(" First") || entry.EndsWith(" Second")));
            }

            // Four registrations resolved (container, log, First, Second), then one Init or Setup each step.
            Assert.That(seen, Is.EqualTo(new[] { 0, 0, 0, 0, 1, 2, 3, 4 }));
        }

        [Test]
        public void Installed_Runs_Once_After_Every_Setup()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<First>());

            container.Install();

            Assert.That(container.Log.Entries, Is.EqualTo(new[] { "Setup registrations", "Init First", "Setup First", "Installed" }));
        }

        [Test]
        public void Installed_Runs_After_Services_Registered_During_The_Install()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<Registrar>());

            container.Install();

            Assert.That(container.Log.Entries, Is.EqualTo(new[] { "Setup registrations", "Init Second", "Setup Second", "Installed" }));
        }

        [Test]
        public void A_Second_Install_Does_Nothing()
        {
            using var container = new TestContainer(c => c.RegisterSingleton<First>());
            container.Install();

            container.Install();

            Assert.That(container.Log.Entries.Count(entry => entry == "Init First"), Is.EqualTo(1));
            Assert.That(container.Log.Entries.Count(entry => entry == "Installed"), Is.EqualTo(1));
        }

        [Test]
        public void Initialize_Runs_Init_Then_Setup()
        {
            using var container = new TestContainer(_ => { });
            container.Install();
            var made = container.Create<First>();

            container.Initialize(made);

            Assert.That(container.Log.Entries.TakeLast(2), Is.EqualTo(new[] { "Init First", "Setup First" }));
        }

        [Test]
        public void Instances_Of_A_Role_Lists_A_Service_Behind_Two_Registrations_Once()
        {
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<Role>();
                c.RegisterSingleton<IRole>(() => c.GetInstance<Role>());
            });
            container.Install();

            Assert.That(container.GetInstancesOf<IRole>(), Is.EqualTo(new[] { container.GetInstance<Role>() }));
        }

        [Test]
        public void Instances_Of_A_Role_Leave_Out_Unregistered_Classes()
        {
            using var container = new TestContainer(_ => { });
            container.Install();
            container.GetInstance<Role>();

            Assert.That(container.GetInstancesOf<IRole>(), Is.Empty);
        }

        [Test]
        public void A_Factory_That_Returns_Null_Throws_Naming_The_Service()
        {
            using var container = new Container();
            container.RegisterSingleton<IRole>(() => null);

            var error = Assert.Throws<InvalidOperationException>(() => container.GetInstance<IRole>());

            Assert.That(error.Message, Does.Contain("IRole"));
        }

        [Test]
        public void Two_Failing_Disposes_Throw_Both()
        {
            var container = new Container();
            container.RegisterSingleton<Failing>();
            container.RegisterSingleton<AlsoFailing>();
            container.GetInstance<Failing>();
            container.GetInstance<AlsoFailing>();

            var error = Assert.Throws<AggregateException>(() => container.Dispose());

            Assert.That(error.InnerExceptions, Has.Count.EqualTo(2));
        }

        // Its Init throws the first time.
        private sealed class FailsOnce : IDependency
        {
            private readonly Log _log;
            private bool _failed;

            public FailsOnce(Log log)
            {
                _log = log;
            }

            public void Init()
            {
                if (!_failed)
                {
                    _failed = true;
                    throw new FormatException();
                }

                _log.Entries.Add("Init FailsOnce");
            }

            public void Setup()
            {
                _log.Entries.Add("Setup FailsOnce");
            }
        }

        [Test]
        public void An_Install_Retried_After_An_Init_Threw_Runs_No_Init_Twice()
        {
            // First comes before FailsOnce in the install, so its Init ran before the throw.
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<First>();
                c.RegisterSingleton<FailsOnce>();
            });
            Assert.Throws<FormatException>(() => container.Install());

            container.Install();

            Assert.That(container.Log.Entries.Count(entry => entry == "Init First"), Is.EqualTo(1));
            Assert.That(container.Log.Entries.Count(entry => entry == "Setup First"), Is.EqualTo(1));
            Assert.That(container.Log.Entries, Does.Contain("Init FailsOnce").And.Contain("Setup FailsOnce"));
            Assert.That(container.IsInstalled, Is.True);
        }

        public interface IChannel
        {
        }

        public class Channel : IChannel, IDependency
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

        // Wraps a channel and is not a dependency itself.
        public class Relay : IChannel
        {
            public readonly IChannel Inner;

            public Relay(IChannel inner)
            {
                Inner = inner;
            }
        }

        public interface IGreeter
        {
            string Greet();
        }

        public class Greeter : IGreeter
        {
            public string Greet()
            {
                return "hi";
            }
        }

        public class Shout : IGreeter
        {
            private readonly IGreeter _inner;

            public Shout(IGreeter inner)
            {
                _inner = inner;
            }

            public string Greet()
            {
                return _inner.Greet() + "!";
            }
        }

        [Test]
        public void A_Decorated_Dependency_Gets_Init_And_Setup_Though_The_Decorator_Is_Not_One()
        {
            var channel = new Channel();
            using var installer = new TestContainer(c =>
            {
                c.RegisterSingleton<IChannel>(() => channel);
                c.RegisterDecorator<IChannel, Relay>();
            });

            installer.Install();

            Assert.That(installer.GetInstance<IChannel>(), Is.InstanceOf<Relay>());
            Assert.That(channel.Inits, Is.EqualTo(1));
            Assert.That(channel.Setups, Is.EqualTo(1));
        }

        [Test, Timeout(10000)]
        public void A_Setup_That_Threw_Halfway_Does_Not_Decorate_Twice_When_Retried()
        {
            using var container = new TestContainer(c =>
            {
                c.RegisterSingleton<IGreeter, Greeter>();
                c.RegisterDecorator<IGreeter, Shout>();
                throw new FormatException("setup");
            });
            Assert.Throws<FormatException>(() => container.Install());
            Assert.Throws<FormatException>(() => container.Install());

            Assert.That(container.GetInstance<IGreeter>().Greet(), Is.EqualTo("hi!"));
        }

        [Test, Timeout(10000)]
        public void A_Failed_Setup_Is_Rethrown_By_InstallSteps_And_Verify()
        {
            using var container = new TestContainer(_ => throw new FormatException("setup"));
            Assert.Throws<FormatException>(() => container.Install());

            Assert.Throws<FormatException>(() => container.InstallSteps().GetEnumerator().MoveNext());
            Assert.Throws<FormatException>(() => container.Verify());
            Assert.That(container.IsInstalled, Is.False);
        }
    }
}
