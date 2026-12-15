namespace Artmann.Ioc.Tests
{
    // RegisterTransient: a class made new for each holder, on purpose.
    public class TransientTests
    {
        private sealed class Copy
        {
        }

        private sealed class CopyDependency : IDependency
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

        private sealed class Holder
        {
            public Holder(CopyDependency copy)
            {
                Copy = copy;
            }

            public CopyDependency Copy { get; }
        }

        private interface IRole
        {
        }

        [Test]
        public void Transient_Is_New_Each_Time()
        {
            using var container = new Container();
            container.RegisterTransient<Copy>();

            Assert.That(container.GetInstance<Copy>(), Is.Not.SameAs(container.GetInstance<Copy>()));
        }

        [Test]
        public void Transient_Is_Not_Listed()
        {
            using var container = new Container();
            container.RegisterTransient<Copy>();

            Assert.That(container.GetCurrentRegistrations(), Is.Empty);
        }

        [Test]
        public void Install_Neither_Makes_Nor_Inits_A_Transient()
        {
            using var container = new Container();
            container.RegisterTransient<CopyDependency>();
            container.RegisterSingleton<Holder>();

            container.Install();

            Assert.That(container.GetInstance<Holder>().Copy.Inits, Is.EqualTo(0));
            Assert.That(container.InitOrder, Is.Empty);
        }

        [Test]
        public void Transient_Already_Handed_Out_Can_Still_Be_Marked()
        {
            using var container = new Container();
            container.GetInstance<Copy>();

            Assert.DoesNotThrow(() => container.RegisterTransient<Copy>());
        }

        [Test]
        public void Transient_Of_A_Singleton_Throws()
        {
            using var container = new Container();
            container.RegisterSingleton<Copy>();

            Assert.Throws<InvalidOperationException>(() => container.RegisterTransient<Copy>());
        }

        [Test]
        public void Transient_Of_An_Interface_Throws()
        {
            using var container = new Container();

            Assert.Throws<ArgumentException>(() => container.RegisterTransient<IRole>());
        }

        [Test]
        public void Singleton_Registered_After_A_Transient_Replaces_It()
        {
            using var container = new Container();
            container.RegisterTransient<Copy>();
            container.RegisterSingleton<Copy>();

            Assert.That(container.GetInstance<Copy>(), Is.SameAs(container.GetInstance<Copy>()));
            Assert.That(container.GetCurrentRegistrations().Select(r => r.ServiceType), Is.EqualTo(new[] { typeof(Copy) }));
        }

        public class Wrapped
        {
        }

        public class Wrapper : Wrapped
        {
            public Wrapper(Wrapped inner)
            {
                Inner = inner;
            }

            public Wrapped Inner { get; }
        }

        [Test]
        public void A_Decorated_Transient_Is_New_And_Wrapped_Each_Time()
        {
            using var container = new Container();
            container.RegisterTransient<Wrapped>();
            container.RegisterDecorator<Wrapped, Wrapper>();

            var first = (Wrapper)container.GetInstance<Wrapped>();
            var second = (Wrapper)container.GetInstance<Wrapped>();

            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.Inner, Is.Not.SameAs(first.Inner));
        }

        public class PlainService
        {
        }

        public class PlainServiceDecorator : PlainService
        {
            public PlainServiceDecorator(PlainService inner)
            {
            }
        }

        [Test]
        public void Transient_Registered_After_Decorated_Singleton_Was_Built_Is_Refused()
        {
            var resolver = new Resolver();
            resolver.RegisterDecorator<PlainService, PlainServiceDecorator>();
            resolver.GetInstance<PlainService>();

            Assert.Throws<InvalidOperationException>(() => resolver.RegisterTransient<PlainService>());
        }

        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        public class Widget
        {
        }

        public class FirstWrap : Widget
        {
            public static ManualResetEventSlim Entered = new();
            public static ManualResetEventSlim Release = new();

            public FirstWrap(Widget inner)
            {
                Inner = inner;
                Entered.Set();
                Release.Wait(Wait);
            }

            public Widget Inner { get; }
        }

        public class SecondWrap : Widget
        {
            public SecondWrap(Widget inner)
            {
                Inner = inner;
            }

            public Widget Inner { get; }
        }

        [Test]
        public void Decorator_Registered_While_A_Transient_Is_Being_Decorated_Is_Not_Silently_Lost()
        {
            FirstWrap.Entered = new ManualResetEventSlim();
            FirstWrap.Release = new ManualResetEventSlim();
            var resolver = new Resolver();
            resolver.RegisterTransient<Widget>();
            resolver.RegisterDecorator<Widget, FirstWrap>();

            var made = Task.Run(() => resolver.GetInstance<Widget>());
            Assert.That(FirstWrap.Entered.Wait(Wait), Is.True);

            Exception? refused = null;
            try
            {
                resolver.RegisterDecorator<Widget, SecondWrap>();
            }
            catch (InvalidOperationException e)
            {
                refused = e;
            }

            FirstWrap.Release.Set();
            Assert.That(made.Wait(Wait), Is.True);

            // Either the late decorator is refused, or this object has it.
            Assert.That(refused != null || made.Result is SecondWrap, Is.True,
                "the decorator was accepted, but the object being made came out without it");
        }
    }
}
