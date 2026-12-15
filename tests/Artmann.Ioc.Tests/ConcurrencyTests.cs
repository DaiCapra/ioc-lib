namespace Artmann.Ioc.Tests
{
    // Waits across threads: a cycle that spans threads throws instead of hanging, and a transient's bookkeeping holds
    // when builds overlap. Every wait has a timeout so a regression fails the test and never blocks the run.
    public class ConcurrencyTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private sealed class SingletonA
        {
            public SingletonA(object? other)
            {
                Other = other;
            }

            public object? Other { get; }
        }

        private sealed class SingletonB
        {
            public SingletonB(object? other)
            {
                Other = other;
            }

            public object? Other { get; }
        }

        // Handed out under two registrations, so the second to be built waits for the first one's initializers.
        private interface IAlias
        {
        }

        private sealed class Shared : IAlias
        {
        }

        private sealed class Holder
        {
        }

        // The constructor of Flaky runs Hook with the number of the call, 1 for the first. The tests run one at a time.
        private class Flaky
        {
            public static Action<int>? Hook;
            private static int calls;

            public Flaky()
            {
                Hook?.Invoke(Interlocked.Increment(ref calls));
            }

            public static void Reset(Action<int>? hook)
            {
                Hook = hook;
                calls = 0;
            }
        }

        private sealed class FlakyDecorator : Flaky
        {
            public FlakyDecorator(Flaky inner)
            {
                Inner = inner;
            }

            public Flaky Inner { get; }
        }

        [TearDown]
        public void ResetFlaky()
        {
            Flaky.Reset(null);
        }

        // Runs the action on its own thread, giving back the exception it threw (null if none). Not the thread pool:
        // a thread stuck by a regression must not starve it.
        private static Task<Exception?> Run(Action action)
        {
            return Task.Factory.StartNew(() =>
            {
                try
                {
                    action();
                    return null;
                }
                catch (Exception e)
                {
                    return e;
                }
            }, TaskCreationOptions.LongRunning);
        }

        private static void AssertCycleOnOneThread(params Task<Exception?>[] tasks)
        {
            Assert.That(Task.WaitAll(tasks, Timeout), Is.True, "A thread is still waiting: the cycle across threads hung.");
            var errors = tasks.Select(task => task.Result).Where(error => error != null).Cast<Exception>().ToList();
            Assert.That(errors, Is.Not.Empty, "Both threads finished without an error.");
            Assert.That(
                errors.Any(error => error is InvalidOperationException
                    && error.Message.Contains("cycle", StringComparison.OrdinalIgnoreCase)),
                Is.True,
                string.Join(" | ", errors.Select(error => error.GetType().Name + ": " + error.Message)));
        }

        [Test]
        public void Singletons_Needing_Each_Other_On_Two_Threads_Throw_A_Cycle()
        {
            var resolver = new Resolver();
            using var aBuilding = new ManualResetEventSlim();
            using var bBuilding = new ManualResetEventSlim();
            resolver.RegisterSingleton(() =>
            {
                // Holds A's lock, waits until B's is held too, then needs B.
                aBuilding.Set();
                bBuilding.Wait(Timeout);
                return new SingletonA(resolver.GetInstance<SingletonB>());
            });
            resolver.RegisterSingleton(() =>
            {
                bBuilding.Set();
                aBuilding.Wait(Timeout);
                return new SingletonB(resolver.GetInstance<SingletonA>());
            });

            try
            {
                var first = Run(() => resolver.GetInstance<SingletonA>());
                var second = Run(() => resolver.GetInstance<SingletonB>());

                AssertCycleOnOneThread(first, second);
            }
            finally
            {
                aBuilding.Set();
                bBuilding.Set();
            }
        }

        [Test]
        public void Initializer_Waiting_On_A_Build_Held_By_Its_Waiter_Throws_A_Cycle()
        {
            var resolver = new Resolver();
            using var initializing = new ManualResetEventSlim();
            using var holding = new ManualResetEventSlim();
            var shared = new Shared();
            resolver.RegisterSingleton<IAlias>(() => shared);
            resolver.RegisterSingleton<Shared>(() => shared);
            // The holder's factory holds its lock, then wants the shared object a second way, which waits for the
            // initializers running on the other thread.
            resolver.RegisterSingleton(() =>
            {
                holding.Set();
                initializing.Wait(Timeout);
                resolver.GetInstance<IAlias>();
                return new Holder();
            });
            // The initializer runs on the first thread to build the shared object; it then needs the holder.
            resolver.RegisterInitializer<Shared>(_ =>
            {
                initializing.Set();
                holding.Wait(Timeout);
                resolver.GetInstance<Holder>();
            });

            try
            {
                var first = Run(() => resolver.GetInstance<Shared>());
                Assert.That(initializing.Wait(Timeout), Is.True, "The initializer never started.");
                var second = Run(() => resolver.GetInstance<Holder>());

                AssertCycleOnOneThread(first, second);
            }
            finally
            {
                initializing.Set();
                holding.Set();
            }
        }

        [Test]
        public void Transient_Build_Failing_While_Another_Succeeds_Still_Refuses_A_Late_Decorator()
        {
            var resolver = new Resolver();
            resolver.RegisterTransient<Flaky>();
            using var firstStarted = new ManualResetEventSlim();
            using var secondDone = new ManualResetEventSlim();
            Flaky.Reset(call =>
            {
                if (call == 1)
                {
                    // Fails only after the second build handed out its object.
                    firstStarted.Set();
                    secondDone.Wait(Timeout);
                    throw new FormatException("first build fails");
                }
            });

            try
            {
                var failing = Run(() => resolver.GetInstance<Flaky>());
                Assert.That(firstStarted.Wait(Timeout), Is.True, "The first build never started.");

                Assert.That(resolver.GetInstance<Flaky>(), Is.Not.Null);
                secondDone.Set();

                Assert.That(failing.Wait(Timeout), Is.True, "The failing build hung.");
                Assert.That(failing.Result, Is.TypeOf<FormatException>());
                Assert.That(
                    () => resolver.RegisterDecorator<Flaky, FlakyDecorator>(),
                    Throws.InvalidOperationException.With.Message.Contains("already been created"));
            }
            finally
            {
                secondDone.Set();
            }
        }

        [Test]
        public void Transient_Whose_First_Build_Failed_Leaves_No_Entry()
        {
            var resolver = new Resolver();
            Flaky.Reset(call =>
            {
                if (call == 1)
                {
                    throw new FormatException("first build fails");
                }
            });

            Assert.That(() => resolver.GetInstance<Flaky>(), Throws.TypeOf<FormatException>());
            Assert.That(resolver.GetCurrentRegistrations(), Is.Empty);

            // Nothing was handed out, so both are still allowed.
            Assert.DoesNotThrow(() => resolver.RegisterDecorator<Flaky, FlakyDecorator>());
            Assert.DoesNotThrow(() => resolver.RegisterSingleton<Flaky>());

            var made = resolver.GetInstance<Flaky>();
            Assert.That(made, Is.TypeOf<FlakyDecorator>());
            Assert.That(((FlakyDecorator)made).Inner, Is.Not.Null);
        }
    }
}
