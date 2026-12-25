namespace Antiphon.Server.Application.Interfaces;

/// <summary>Executes an administrator-configured extension of a single backend kind.</summary>
public interface IReviewExtensionBackend
{
    string Kind { get; }

    Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct);
}
