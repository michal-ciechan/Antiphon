using Antiphon.GitInProcess;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Unit")]
public sealed class BoundedCacheTests
{
    // It once refused every new key after its limit: each git question of a later environment then started git again.
    [Test]
    public void a_full_cache_still_keeps_the_newest_answer()
    {
        var cache = new BoundedCache<string>(4);
        for (var i = 0; i < 20; i++)
        {
            cache.Set("key-" + i, "answer-" + i);
            cache.Get("key-" + i).ShouldBe("answer-" + i);
            cache.Count.ShouldBeLessThanOrEqualTo(4);
        }
    }

    // More environments than places: the few in steady use are asked for once, not again after each filling.
    [Test]
    public void an_answer_in_use_stays_while_others_pass_through()
    {
        var cache = new BoundedCache<string>(8);
        cache.Set("server", "1");
        cache.Set("runner", "2");
        for (var i = 0; i < 1000; i++)
        {
            cache.Set("passing-" + i, "x");
            (cache.Get("server"), cache.Get("runner")).ShouldBe(("1", "2"), "after " + (i + 1) + " others");
        }
    }

    [Test]
    public void an_answer_nobody_uses_goes()
    {
        var cache = new BoundedCache<string>(4);
        cache.Set("idle", "1");
        for (var i = 0; i < 4; i++) cache.Set("passing-" + i, "x");
        cache.Get("idle").ShouldBeNull();
    }

    [Test]
    public void a_new_answer_replaces_the_old_one_wherever_it_is_held()
    {
        var cache = new BoundedCache<string>(4);
        cache.Set("a", "old");
        cache.Set("b", "x");
        cache.Set("c", "x"); // "a" is in the older half now
        cache.Set("a", "new");
        cache.Get("a").ShouldBe("new");
        for (var i = 0; i < 4; i++) cache.Set("passing-" + i, "x");
        cache.Get("a").ShouldBeNull("the old answer never comes back");
    }

    [Test]
    public void a_settled_answer_never_replaces_a_newer_one()
    {
        var cache = new BoundedCache<string>(4);
        cache.Set("a", "old".ToUpperInvariant());
        var old = cache.Get("a")!;
        cache.Set("a", "new");
        cache.Replace("a", "old, settled", old);
        cache.Get("a").ShouldBe("new");
        cache.Replace("a", "new, settled", cache.Get("a")!);
        cache.Get("a").ShouldBe("new, settled");
    }
}
