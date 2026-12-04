using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public static class WorkingDirectoryQuery
{
    public const string PatternEscape = "!";
    public const string Collation = "C";

    public static Expression<Func<T, bool>> ForPattern<T>(
        Expression<Func<T, string?>> storedPath, string pattern)
    {
        ArgumentNullException.ThrowIfNull(storedPath);
        var probe = new CandidateProbe(pattern + "%", pattern);
        var column = storedPath.Body;
        var slashed = Expression.Call(column, StringReplace, Expression.Constant("\\"), Expression.Constant("/"));
        var trimmed = Expression.Call(slashed, StringTrimEnd, Expression.Constant('/'));
        var body = Expression.AndAlso(
            Expression.AndAlso(
                Expression.NotEqual(column, Expression.Constant(null, typeof(string))),
                LikeUnderC(slashed, Expression.Property(Expression.Constant(probe), nameof(CandidateProbe.Prefix)))),
            LikeUnderC(trimmed, Expression.Property(Expression.Constant(probe), nameof(CandidateProbe.Pattern))));
        return Expression.Lambda<Func<T, bool>>(body, storedPath.Parameters);
    }

    private static MethodCallExpression LikeUnderC(Expression text, Expression pattern) =>
        Expression.Call(
            Like,
            Expression.Constant(EF.Functions),
            Expression.Call(
                Expression.Call(Collate, Expression.Constant(EF.Functions), text, Expression.Constant(Collation)),
                StringToLower),
            pattern,
            Expression.Constant(PatternEscape));

    private static readonly MethodInfo StringReplace =
        typeof(string).GetMethod(nameof(string.Replace), [typeof(string), typeof(string)])!;

    private static readonly MethodInfo StringTrimEnd =
        typeof(string).GetMethod(nameof(string.TrimEnd), [typeof(char)])!;

    private static readonly MethodInfo StringToLower =
        typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;

    private static readonly MethodInfo Like =
        typeof(DbFunctionsExtensions).GetMethod(
            nameof(DbFunctionsExtensions.Like),
            [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)])!;

    private static readonly MethodInfo Collate =
        typeof(RelationalDbFunctionsExtensions).GetMethod(nameof(RelationalDbFunctionsExtensions.Collate))!
            .MakeGenericMethod(typeof(string));

    // Member accesses on a closure-like object, so EF Core sends the patterns as SQL parameters
    // instead of inlining them as literals.
    private sealed class CandidateProbe(string prefix, string pattern)
    {
        public string Prefix { get; } = prefix;

        public string Pattern { get; } = pattern;
    }
}
