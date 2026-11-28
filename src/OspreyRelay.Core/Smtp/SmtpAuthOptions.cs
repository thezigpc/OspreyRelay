using OspreyRelay.Core.Config;

namespace OspreyRelay.Core.Smtp;

/// <summary>Credentials local SMTP clients must present when "Require SMTP authentication" is on.</summary>
public sealed record SmtpAuthOptions(string Username, string Password)
{
    /// <summary>Returns the auth requirement for this config, or null when authentication is off.</summary>
    public static SmtpAuthOptions? FromConfig(RelayConfig cfg) =>
        cfg.RequireSmtpAuth ? new SmtpAuthOptions(cfg.SmtpUsername, cfg.SmtpPassword) : null;
}
