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
        var cache = new BoundedCache<string>(3);
        for (var i = 0; i < 10; i++)
        {
            cache.Set("key-" + i, "answer-" + i);
            cache.Get("key-" + i).ShouldBe("answer-" + i);
            cache.Count.ShouldBeLessThanOrEqualTo(3);
        }
    }

    [Test]
    public void a_known_key_is_replaced_in_a_full_cache_and_drops_no_other()
    {
        var cache = new BoundedCache<string>(2);
        cache.Set("a", "1");
        cache.Set("b", "1");
        cache.Set("a", "2");
        (cache.Get("a"), cache.Get("b")).ShouldBe(("2", "1"));
    }

    [Test]
    public void a_settled_answer_never_replaces_a_newer_one()
    {
        var cache = new BoundedCache<string>(2);
        cache.Set("a", "old");
        cache.Set("a", "new");
        cache.Replace("a", "old, settled", "old");
        cache.Get("a").ShouldBe("new");
        cache.Replace("a", "new, settled", "new");
        cache.Get("a").ShouldBe("new, settled");
    }
}
