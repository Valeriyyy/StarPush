using Application.Bindings;
using Application.Mappers;
using Application.Targets;
using Application.Usage;
using Database.Models;
using Database.Repositories.Interfaces;
using DTO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Salesforce;
using Salesforce.Auth;
using System.ComponentModel.DataAnnotations;

namespace Application.Connections;

/// <inheritdoc />
public sealed class OrgConnectionService : IOrgConnectionService {
    private readonly IOrgConnectionRepository _repository;
    private readonly IOrgConnectionProvider _provider;
    private readonly ISecretProtector _protector;
    private readonly ISalesforceTokenClient _tokenClient;
    private readonly ISalesforceBootstrapClient _bootstrapClient;
    private readonly IBootstrapStateStore _stateStore;
    private readonly IOrgSelfConfigurator _selfConfigurator;
    private readonly IConfigurationChangeSignal _changeSignal;
    private readonly ITargetConnectionProvider _targetConnections;
    private readonly IApiUsageService _apiUsage;
    private readonly SalesforceConfig _config;
    private readonly ILogger<OrgConnectionService> _logger;
    private readonly TimeProvider _time;

    public OrgConnectionService(IOrgConnectionRepository repository, IOrgConnectionProvider provider,
        ISecretProtector protector, ISalesforceTokenClient tokenClient, ISalesforceBootstrapClient bootstrapClient,
        IBootstrapStateStore stateStore, IOrgSelfConfigurator selfConfigurator,
        IConfigurationChangeSignal changeSignal, ITargetConnectionProvider targetConnections, IApiUsageService apiUsage,
        IOptions<SalesforceConfig> config, ILogger<OrgConnectionService> logger, TimeProvider time) {
        _repository = repository;
        _provider = provider;
        _protector = protector;
        _tokenClient = tokenClient;
        _bootstrapClient = bootstrapClient;
        _stateStore = stateStore;
        _selfConfigurator = selfConfigurator;
        _changeSignal = changeSignal;
        _targetConnections = targetConnections;
        _apiUsage = apiUsage;
        _config = config.Value;
        _logger = logger;
        _time = time;
    }

    public async Task<OrgConnectionDTO> GetAsync(CancellationToken cancellationToken = default) {
        var connection = await _provider.GetAsync(cancellationToken).ConfigureAwait(false);
        return connection.ToDto(_config.CallbackUrl ?? "", DescribeSecretProtection(connection));
    }

    public async Task<OrgConnectionDTO> SaveAsync(SaveOrgConnectionDTO request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);

        Validate(request);
        RequireCallbackUrl();

        if (!_protector.IsAvailable) {
            // Refused rather than stored in the clear. An application that protects nothing while claiming to
            // is worse than one that says it cannot yet.
            throw new ValidationException(
                "This application cannot store a credential because no protecting key is available. Supply a " +
                "protecting certificate through DataProtection:ProtectingCertificate and restart. Looked at: " +
                $"{_protector.ProtectingKeyDescription}.");
        }

        var existing = await _provider.GetAsync(cancellationToken).ConfigureAwait(false);

        // Editing a Connected connection is allowed on purpose. It is the scenario the org-mismatch refusal
        // exists for: a user re-points the Run-as User at another org's user, verification discovers a
        // different org id, and refuses. Blocking the edit here would make that guard unreachable and turn a
        // clear refusal into a vaguer "Disconnect first" for edits that are perfectly legitimate.
        //
        // The keypair is reused when one already exists. Regenerating it would silently invalidate the
        // certificate Salesforce holds, so correcting a typo in a username would break authentication and
        // require re-registering the certificate by hand.
        var keypair = existing is null ? SigningKeypairFactory.Create(_time.GetUtcNow()) : null;

        var saved = await _repository.UpsertAsync(new OrgConnection {
            ConsumerKey = request.ConsumerKey.Trim(),
            AdministeringUsername = request.AdministeringUsername.Trim(),
            RunAsUsername = request.RunAsUsername.Trim(),
            IsSandbox = request.IsSandbox,
            SigningPrivateKey = keypair is null ? existing!.SigningPrivateKey : _protector.Protect(keypair.PrivateKeyPem),
            SigningCertificate = keypair?.CertificatePem ?? existing!.SigningCertificate,
            CertificateFingerprint = keypair?.Fingerprint ?? existing!.CertificateFingerprint,
            CertificateExpiresAt = keypair?.ExpiresAt ?? existing!.CertificateExpiresAt
        }, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.ConsumerSecret)) {
            await _repository.SaveBootstrapSecretsAsync(
                _protector.Protect(request.ConsumerSecret.Trim()), null, cancellationToken).ConfigureAwait(false);
        }

        _provider.Invalidate();
        _tokenClient.ClearCache();
        _changeSignal.Signal();

        _logger.LogInformation(
            "Org Connection saved for Consumer Key {ConsumerKey}; Signing Certificate {Fingerprint} expires {Expiry:u}",
            saved.ConsumerKey, saved.CertificateFingerprint, saved.CertificateExpiresAt);

        return await GetAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<BootstrapStartDTO> StartBootstrapAsync(CancellationToken cancellationToken = default) {
        var connection = await RequireConnectionAsync(cancellationToken).ConfigureAwait(false);
        var callbackUrl = RequireCallbackUrl();

        if (connection.BootstrapConsumerSecret is null) {
            throw new ValidationException(
                "The Consumer Secret is needed for the one-time browser approval. Save it with the connection " +
                "details first; it is discarded once the connection works.");
        }

        var request = _stateStore.Issue();

        return new BootstrapStartDTO {
            AuthorizeUrl = _bootstrapClient.BuildAuthorizeUrl(SalesforceLoginHost.For(connection.IsSandbox),
                connection.ConsumerKey, callbackUrl, request.State, request.CodeVerifier)
        };
    }

    public async Task<OrgConnectionDTO> CompleteBootstrapAsync(string code, string state,
        CancellationToken cancellationToken = default) {
        if (!_stateStore.TryConsume(state, out var codeVerifier)) {
            // Not "try again": an unrecognised state is either a replay or a callback this application never
            // started, and neither should be exchanged for a token.
            throw new ValidationException(
                "This authorization callback does not match a Bootstrap this application started, or it has " +
                "expired. Start the connection again from the setup screen.");
        }

        if (string.IsNullOrWhiteSpace(code)) {
            throw new ValidationException("Salesforce returned no authorization code.");
        }

        var connection = await RequireConnectionAsync(cancellationToken).ConfigureAwait(false);
        var callbackUrl = RequireCallbackUrl();

        if (connection.BootstrapConsumerSecret is null) {
            throw new ValidationException(
                "The Consumer Secret needed to complete the Bootstrap is not stored. Save the connection " +
                "details again, then retry.");
        }

        var consumerSecret = _protector.Unprotect(connection.BootstrapConsumerSecret);

        var session = await _bootstrapClient.ExchangeCodeAsync(
            SalesforceLoginHost.For(connection.IsSandbox), connection.ConsumerKey, consumerSecret, callbackUrl,
            code, codeVerifier, cancellationToken).ConfigureAwait(false);

        // Kept until the first JWT succeeds, not until the deploy returns. A metadata deploy is eventually
        // consistent, so "configured, JWT not working yet" is expected — and this session is the only way to
        // retry without sending the user back through Setup.
        await _repository.SaveBootstrapSecretsAsync(
            connection.BootstrapConsumerSecret,
            session.RefreshToken is null ? null : _protector.Protect(session.RefreshToken),
            cancellationToken).ConfigureAwait(false);
        _provider.Invalidate();

        var configuration = await _selfConfigurator.ConfigureAsync(
            session.AccessToken!, session.InstanceUrl!, connection.SigningCertificate, cancellationToken)
            .ConfigureAwait(false);

        // Kept on the connection, not only logged: a user who reaches this point is mid-setup, and the steps left
        // to do by hand have to be in front of them on the Org Connection page.
        await _repository.SaveSelfConfigurationAsync(configuration.Configured, configuration.Summary,
            configuration.ManualSteps, _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
        _provider.Invalidate();

        if (configuration.Configured) {
            _logger.LogInformation("Self-Configuration complete: {Summary}", configuration.Summary);
        } else {
            _logger.LogWarning("Self-Configuration did not run: {Summary}", configuration.Summary);
            foreach (var step in configuration.ManualSteps) {
                _logger.LogWarning("Manual Registration step: {Step}", step);
            }
        }

        return await VerifyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OrgConnectionDTO> VerifyAsync(CancellationToken cancellationToken = default) {
        await RequireConnectionAsync(cancellationToken).ConfigureAwait(false);

        _tokenClient.ClearCache();

        try {
            // Both identities, because both are used in normal operation and both need pre-authorization.
            // Verifying only one leaves the other to fail later, during work the user is not watching.
            await _tokenClient.ForceRefreshAsync(SalesforceIdentity.RunAsUser, cancellationToken).ConfigureAwait(false);
            await _tokenClient.ForceRefreshAsync(SalesforceIdentity.AdministeringUser, cancellationToken).ConfigureAwait(false);

            // Only now is the borrowed session surplus.
            await _repository.PurgeBootstrapSecretsAsync(cancellationToken).ConfigureAwait(false);
            _provider.Invalidate();
            _changeSignal.Signal();
        } catch (SalesforceOAuthException) {
            // Already recorded onto the connection by the token client, and the read model carries the raw
            // Salesforce text plus any translation. Rethrowing here would say the same thing twice.
            _provider.Invalidate();
        }

        return await GetAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DisconnectPreviewDTO> PreviewDisconnectAsync(CancellationToken cancellationToken = default) {
        var counts = await _repository.CountOrgScopedStateAsync(cancellationToken).ConfigureAwait(false);
        return counts.ToPreviewDto();
    }

    public async Task<DisconnectPreviewDTO> DisconnectAsync(ConfirmDisconnectDTO confirmation,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(confirmation);

        var counts = await _repository.CountOrgScopedStateAsync(cancellationToken).ConfigureAwait(false);

        // The confirmation names counts so a caller that has not looked at what it is destroying cannot
        // satisfy it by accident, and so a Binding created since the preview aborts rather than vanishes.
        if (confirmation.ExpectedBindings != counts.Bindings ||
            confirmation.ExpectedFieldMappings != counts.FieldMappings) {
            throw new ValidationException(
                $"Disconnect was confirmed for {confirmation.ExpectedBindings} Binding(s) and " +
                $"{confirmation.ExpectedFieldMappings} Field Mapping(s), but there are now {counts.Bindings} " +
                $"and {counts.FieldMappings}. Nothing has been destroyed. Review the preview and confirm again.");
        }

        // The Target Connection is the one thing a Salesforce Disconnect destroys that a user might not expect
        // it to, so its loss has to be confirmed as explicitly as the counts are.
        if (confirmation.ExpectedTargetConnection != (counts.TargetConnection is not null)) {
            throw new ValidationException(counts.TargetConnection is null
                ? "Disconnect was confirmed as destroying a Target Connection, but none is configured. Nothing has been destroyed."
                : $"Disconnect will also destroy the Target Connection ({counts.TargetConnection}), and the confirmation " +
                  "did not acknowledge that. Nothing has been destroyed. Review the preview and confirm again.");
        }

        // The Target Connection goes with the rest, so Writeback is taken down in its database first, while it can
        // still be reached; otherwise its replication slot keeps changes forever for a reader that is gone.
        await _targetConnections.DisarmWritebackAsync(cancellationToken).ConfigureAwait(false);

        var destroyed = await _repository.DeleteConnectionAndOrgScopedStateAsync(cancellationToken).ConfigureAwait(false);

        _provider.Invalidate();
        _targetConnections.Invalidate();
        _tokenClient.ClearCache();
        _apiUsage.Clear();
        _changeSignal.Signal();

        return destroyed.ToPreviewDto();
    }

    public async Task<string> GetCertificatePemAsync(CancellationToken cancellationToken = default) {
        var connection = await RequireConnectionAsync(cancellationToken).ConfigureAwait(false);
        return connection.SigningCertificate;
    }

    private async Task<OrgConnection> RequireConnectionAsync(CancellationToken cancellationToken) {
        return await _provider.GetAsync(cancellationToken).ConfigureAwait(false)
               ?? throw new KeyNotFoundException(
                   "No Org Connection has been set up. Supply the connection details first.");
    }

    private static void Validate(SaveOrgConnectionDTO request) {
        if (string.IsNullOrWhiteSpace(request.ConsumerKey)) {
            throw new ValidationException("The Consumer Key is required. Copy it from the External Client App in Setup.");
        }
        if (string.IsNullOrWhiteSpace(request.AdministeringUsername)) {
            throw new ValidationException("The Administering User's username is required.");
        }
        if (string.IsNullOrWhiteSpace(request.RunAsUsername)) {
            throw new ValidationException("The Run-as User's username is required.");
        }
    }

    private string RequireCallbackUrl() {
        if (_config.ValidateCallbackUrl() is { } problem) {
            throw new ValidationException(problem);
        }

        return _config.CallbackUrl!;
    }

    private SecretProtectionDTO DescribeSecretProtection(OrgConnection? connection) {
        if (_protector.IsAvailable) {
            // A stored key that will not decrypt is the case that must never read as "not configured yet".
            if (connection is not null && !_protector.TryUnprotect(connection.SigningPrivateKey, out _)) {
                return new SecretProtectionDTO {
                    Status = "Unreadable",
                    ProtectingKey = _protector.ProtectingKeyDescription,
                    Guidance =
                        "A Signing Keypair is stored but cannot be decrypted with the protecting key that is " +
                        "present. Restore the original protecting certificate and key ring. Do not re-run " +
                        "setup: it would generate a new keypair, orphan the External Client App in Salesforce, " +
                        "and hide the fact that a key went missing."
                };
            }

            return new SecretProtectionDTO {
                Status = "Ready",
                ProtectingKey = _protector.ProtectingKeyDescription
            };
        }

        return new SecretProtectionDTO {
            Status = connection is null ? "NotConfigured" : "Unreadable",
            ProtectingKey = _protector.ProtectingKeyDescription,
            Guidance = connection is null
                ? "No protecting certificate is configured, so no credential can be stored yet. Supply one " +
                  "through DataProtection:ProtectingCertificate and restart."
                : "A credential is stored but no protecting key is available to read it. Restore the " +
                  "protecting certificate rather than re-running setup."
        };
    }
}
