namespace DotRack.Plugin.Mirror.Security;

/// <summary>
/// Injectable environment variable accessor to keep credential resolution deterministic in unit tests.
/// </summary>
public interface IEnvironmentVariableProvider
{
    /// <summary>
    /// Retrieves the value of the specified environment variable, or <see langword="null"/> if not set.
    /// </summary>
    string? GetEnvironmentVariable(string name);
}

/// <summary>
/// Default <see cref="IEnvironmentVariableProvider"/> delegating to <see cref="Environment.GetEnvironmentVariable(string)"/>.
/// </summary>
public sealed class SystemEnvironmentVariableProvider : IEnvironmentVariableProvider
{
    /// <inheritdoc />
    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
}
