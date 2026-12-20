using System.Reflection;

namespace Antiphon.Tests.Review;

public class ReviewTestPort : DispatchProxy
{
    private Func<string, object?[], object?>? _call;
    public static T For<T>(Func<string, object?[], object?>? call = null) where T : class
    {
        var port = Create<T, ReviewTestPort>();
        ((ReviewTestPort)(object)port)._call = call;
        return port;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        _call is null ? throw new NotSupportedException(method!.Name) : _call(method!.Name, args ?? []);
}
