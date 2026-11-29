using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.Core.Routing;

namespace OspreyRelay.Core.Smtp;

/// <summary>
/// "Email relay" for editions without a cloud mail service (Osprey Relay Edge): every relayed
/// message goes to the global smarthost in Settings. Rule-level smarthost overrides still use
/// the SmarthostRelay destination as before.
/// </summary>
public sealed class SmarthostMailSender : IMailSender
{
    private readonly ConfigManager _config;
    private readonly RelayLogger _logger;

    public SmarthostMailSender(ConfigManager config, RelayLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task SendAsync(ReceivedEmail email, RouteDecision decision, CancellationToken ct)
    {
        var c = _config.Config;
        if (string.IsNullOrWhiteSpace(c.SmarthostHost))
            throw new InvalidOperationException("No smarthost is configured. Set one in Settings → General → Smarthost.");

        var sh = new SmarthostConfig(c.SmarthostHost, c.SmarthostPort, c.SmarthostTls, c.SmarthostUsername,
            c.SmarthostPassword, c.SmarthostUseOriginalFrom, c.FallbackSenderEmail);
        await new SmtpSmarthostSender(_config, _logger).SendAsync(
            email, sh, ct, deliveryToAddress: decision.DeliveryToAddress, rewriteToHeader: decision.RewriteToHeader);
        _logger.Success($"Relayed via {sh.Host}:{sh.Port}: {email.EnvelopeFrom} → " +
                        (decision.DeliveryToAddress ?? string.Join(",", email.EnvelopeTo)));
    }

    public void RefreshClient() { }

    public Task<string> GetAccessTokenAsync(CancellationToken ct) =>
        throw new NotSupportedException("Edge has no cloud account; there is no access token.");
}
