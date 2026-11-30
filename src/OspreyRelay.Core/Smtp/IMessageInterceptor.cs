namespace OspreyRelay.Core.Smtp;

/// <summary>
/// Gets first look at every received email, before the routing rules. Used by the fax module:
/// mail to a fax address (5551234567@fax.local, fax+number@..., a subject trigger) becomes a fax
/// job instead of being relayed.
///
/// Return null to let normal processing carry on. An interceptor may remove the recipients it
/// handled from <see cref="ReceivedEmail.EnvelopeTo"/> and return null, so the remaining
/// (ordinary) recipients are still relayed. Return a result to finish the message there.
/// </summary>
public interface IMessageInterceptor
{
    Task<MessageProcessor.ProcessResult?> InterceptAsync(ReceivedEmail email, CancellationToken ct);
}
