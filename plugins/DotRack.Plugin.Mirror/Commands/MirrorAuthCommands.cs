using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing <c>dotrack.mirror</c> credentials via <see cref="ISecretStore"/> (<c>dotrack mirror auth</c>).
/// </summary>
[Command("auth", Description = "Manage mirror credentials securely via DotRack ISecretStore.")]
public sealed class MirrorAuthCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Stores or updates a credential under the <c>dotrack.mirror</c> secret scope.
/// </summary>
[Command("set", Description = "Store a credential in ISecretStore under scope 'dotrack.mirror'.")]
public sealed class MirrorAuthSetCommand : CommandBase<MirrorAuthCommand>
{
    [Argument(0, "kind", Description = "Credential kind: agent-secret, caller-token, or relay-api-token.", Required = true)]
    public string Kind { get; set; } = string.Empty;

    [Option("-a|--agent-id", Description = "Optional target agent ID for node-scoped credentials.")]
    public string? AgentId { get; set; }

    [Option("--value", Description = "Secret value to persist (prefer --token-stdin to avoid shell history).")]
    public string? Value { get; set; }

    [Option("--token-stdin", Description = "Read the secret value from standard input (trailing newlines trimmed).")]
    public bool TokenStdin { get; set; }

    [Option("--allow-cleartext-fallback", Description = "Allow 0600 file fallback on headless Unix environments without a keyring.")]
    public bool AllowCleartextFallback { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var parsedKind = MirrorSecretKeys.ParseKind(Kind, "mirror auth set");
        var storeKey = MirrorSecretKeys.BuildStoreKey(parsedKind, AgentId, "mirror auth set");

        if (TokenStdin && Value is not null)
        {
            throw new CommandUsageException(
                "Specify either --token-stdin or --value, not both.",
                "mirror auth set",
                "--token-stdin");
        }

        string? rawSecret;
        if (TokenStdin)
        {
            rawSecret = await context.Streams.StandardInput
                .ReadToEndAsync(cancellationToken)
                .ConfigureAwait(false);
            rawSecret = rawSecret.TrimEnd('\r', '\n');
        }
        else if (Value is not null)
        {
            rawSecret = Value;
        }
        else
        {
            throw new CommandUsageException(
                "A secret value is required. Pass --token-stdin (recommended) or --value <SECRET>.",
                "mirror auth set",
                "--token-stdin");
        }

        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            throw new CommandUsageException(
                "Secret value cannot be empty or whitespace.",
                "mirror auth set");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var allowFallback = AllowCleartextFallback || settings.AllowCleartextSecretFallback;

        try
        {
            context.Secrets.SetSecret(
                MirrorProtocolConstants.SecretStoreScope,
                storeKey,
                rawSecret,
                new SecretStoreOptions { AllowClearTextFallback = allowFallback });
        }
        catch (SecretStoreException ex)
        {
            var hint = allowFallback
                ? string.Empty
                : " Pass --allow-cleartext-fallback or set mirror:allowCleartextSecretFallback=true on headless Unix hosts without a keyring.";
            context.Output.WriteError($"[mirror:secret_store_error] {ex.Message}{hint}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Stored = false,
                    Scope = MirrorProtocolConstants.SecretStoreScope,
                    Kind = MirrorSecretKeys.GetCanonicalName(parsedKind),
                    Key = storeKey,
                    ErrorCode = "secret_store_error",
                    ex.Message,
                });
            }

            return ExitCodes.RuntimeError;
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(AgentId) ? null : AgentId.Trim();

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Stored = true,
                Scope = MirrorProtocolConstants.SecretStoreScope,
                Kind = MirrorSecretKeys.GetCanonicalName(parsedKind),
                Key = storeKey,
                AgentId = normalizedAgentId,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Stored credential '{storeKey}' in scope '{MirrorProtocolConstants.SecretStoreScope}'.");
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// Displays credential configuration metadata without ever revealing plaintext secret values.
/// </summary>
[Command("show", Description = "Show configured credential keys and resolution sources (never prints secret values).")]
public sealed class MirrorAuthShowCommand(MirrorCredentialResolver credentialResolver) : CommandBase<MirrorAuthCommand>
{
    private readonly MirrorCredentialResolver _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));

    [Option("-a|--agent-id", Description = "Optional agent ID to inspect effective node-scoped credential resolution.")]
    public string? AgentId { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var validatedAgentId = string.IsNullOrWhiteSpace(AgentId)
            ? null
            : AgentIdValidator.ValidateOrThrow(AgentId, "mirror auth show", "--agent-id");

        var storedKeys = context.Secrets.ListKeys(MirrorProtocolConstants.SecretStoreScope);

        var agentSecret = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.AgentSecret, validatedAgentId);
        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, validatedAgentId);
        var relayApiToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.RelayApiToken);

        var effective = new[]
        {
            BuildEffectiveView(MirrorSecretKeys.DefaultAgentSecretKey, agentSecret),
            BuildEffectiveView(MirrorSecretKeys.DefaultCallerTokenKey, callerToken),
            BuildEffectiveView(MirrorSecretKeys.DefaultRelayApiTokenKey, relayApiToken),
        };

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Scope = MirrorProtocolConstants.SecretStoreScope,
                AgentId = validatedAgentId,
                StoredKeys = storedKeys,
                Effective = effective,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Scope: {MirrorProtocolConstants.SecretStoreScope}");
            if (validatedAgentId is not null)
            {
                context.Output.WriteResultLine($"Agent ID: {validatedAgentId}");
            }

            context.Output.WriteResultLine($"Stored keys ({storedKeys.Count}): {(storedKeys.Count == 0 ? "(none)" : string.Join(", ", storedKeys))}");
            foreach (var entry in effective)
            {
                var status = entry.Configured
                    ? $"configured ({entry.Source}: {entry.SourceIdentifier})"
                    : "not configured";
                context.Output.WriteResultLine($"  {entry.Kind}: {status}");
            }
        }

        return Task.FromResult(ExitCodes.Success);
    }

    private static EffectiveCredentialStatus BuildEffectiveView(string kind, ResolvedSecret resolved)
    {
        return new EffectiveCredentialStatus(
            Kind: kind,
            Configured: resolved.HasValue,
            Source: resolved.Source.ToString(),
            SourceIdentifier: resolved.SourceIdentifier);
    }

    private sealed record EffectiveCredentialStatus(
        string Kind,
        bool Configured,
        string Source,
        string? SourceIdentifier);
}

/// <summary>
/// Deletes one or all credentials stored under the <c>dotrack.mirror</c> secret scope.
/// </summary>
[Command("clear", Description = "Remove stored mirror credentials from ISecretStore.")]
public sealed class MirrorAuthClearCommand : CommandBase<MirrorAuthCommand>
{
    [Argument(0, "kind", Description = "Credential kind to delete (agent-secret, caller-token, relay-api-token), or omit with --all.", Required = false)]
    public string? Kind { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID for deleting a node-scoped credential.")]
    public string? AgentId { get; set; }

    [Option("--all", Description = "Delete all credentials stored in the dotrack.mirror scope.")]
    public bool All { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (All)
        {
            if (!string.IsNullOrWhiteSpace(Kind) || !string.IsNullOrWhiteSpace(AgentId))
            {
                throw new CommandUsageException(
                    "Do not combine --all with a specific credential kind or --agent-id.",
                    "mirror auth clear",
                    "--all");
            }

            var existingKeys = context.Secrets.ListKeys(MirrorProtocolConstants.SecretStoreScope);
            var deletedKeys = new List<string>(existingKeys.Count);

            foreach (var key in existingKeys)
            {
                if (context.Secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, key))
                {
                    deletedKeys.Add(key);
                }
            }

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Scope = MirrorProtocolConstants.SecretStoreScope,
                    ClearedAll = true,
                    DeletedCount = deletedKeys.Count,
                    DeletedKeys = deletedKeys,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Cleared {deletedKeys.Count} credential(s) from scope '{MirrorProtocolConstants.SecretStoreScope}'.");
            }

            return Task.FromResult(ExitCodes.Success);
        }

        if (string.IsNullOrWhiteSpace(Kind))
        {
            throw new CommandUsageException(
                "Specify a credential kind (agent-secret, caller-token, relay-api-token) or pass --all.",
                "mirror auth clear",
                "kind");
        }

        var parsedKind = MirrorSecretKeys.ParseKind(Kind, "mirror auth clear");
        var storeKey = MirrorSecretKeys.BuildStoreKey(parsedKind, AgentId, "mirror auth clear");
        var deleted = context.Secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, storeKey);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Scope = MirrorProtocolConstants.SecretStoreScope,
                Key = storeKey,
                Deleted = deleted,
            });
        }
        else
        {
            context.Output.WriteResultLine(deleted
                ? $"Deleted credential '{storeKey}' from scope '{MirrorProtocolConstants.SecretStoreScope}'."
                : $"Credential '{storeKey}' was not found in scope '{MirrorProtocolConstants.SecretStoreScope}'.");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}
