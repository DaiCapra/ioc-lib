namespace Artmann.Ioc;

// A service the install starts: Init on every service of a wave first, then Setup on each, both in dependency order.
public interface IDependency
{
    void Init();

    void Setup();
}
