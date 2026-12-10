namespace ModsDude.Client.Core.Tests;

/// <summary>Reports on the calling thread, unlike <see cref="Progress{T}"/>, so a test sees every report in order.</summary>
public sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
