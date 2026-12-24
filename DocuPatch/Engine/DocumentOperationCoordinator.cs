namespace DocuPatch.Engine;

/// <summary>
/// Serializes document operations that share the mutable document cache and ID registry.
/// </summary>
public sealed class DocumentOperationCoordinator
{
    private readonly object _gate = new();

    public T Execute<T>(Func<T> operation)
    {
        lock (_gate)
        {
            return operation();
        }
    }
}
