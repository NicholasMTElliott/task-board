namespace TaskBoard.Worker.Clients;

/// <summary>
/// Thrown when a registered secret (the Claude setup token) was found in something the worker
/// would commit, store or push. The card goes to Error. The message holds a relative path only,
/// never the secret. Never triggers role fallback. When it replaces another failure (a leak outranks
/// a rate limit or a cancel), that failure is kept as <see cref="Exception.InnerException"/> for diagnostics.
/// </summary>
public sealed class SecretLeakException : InvalidOperationException
{
    public SecretLeakException(string message) : base(message) { }

    public SecretLeakException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// Logging prints <c>ToString()</c>, which would print the inner exception chain, and a provider
    /// exception can hold the token in its message. Print the leak message and only the inner TYPE name.
    /// The inner exception itself stays on the object for in-process handling.
    /// </summary>
    public override string ToString() =>
        $"{GetType().FullName}: {Message}"
        + (InnerException is null ? "" : $" (original failure: {InnerException.GetType().Name})")
        + (StackTrace is null ? "" : Environment.NewLine + StackTrace);
}
