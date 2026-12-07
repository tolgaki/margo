namespace Margo.Cloud.Core;

/// <summary>
/// Who one agent works for, as the packaged core needs it: whose private state it opens, who approves its actions, and
/// whose Microsoft 365 data a principal's Work IQ token must belong to. No Python equivalent: the seam that lets a
/// host other than Margo Cloud (one with its own accounts, such as Alex) reuse the guard, the approvals and the reply
/// policy without an Agent 365 instance.
/// </summary>
/// <remarks>
/// <para>Margo Cloud binds with <see cref="InstanceBinding"/>, where the approver and the Work IQ principal are the
/// same Entra object ID. A host with its own accounts binds with <see cref="AccountBinding"/>, where the approver is
/// its own account ID and the Work IQ principal, if any, is the directory object ID of a Microsoft account the person
/// connected.</para>
/// <para>Every value comes from authenticated data recorded by the host, never from message content.</para>
/// </remarks>
public interface IAgentBinding
{
    /// <summary>The private-state account key: the ledger, memory and approvals this binding may open. Never an email
    /// address or display name.</summary>
    string Account { get; }

    /// <summary>The agent's own sender ID; messages from it are never answered.</summary>
    string AgentUserId { get; }

    /// <summary>Whose decision approves an action: the person whose tap on an approval card counts (see
    /// <see cref="ApprovalActor"/> for what the card records).</summary>
    string ApproverId { get; }

    /// <summary>
    /// The actor an approval records and an execution claim must carry as <c>approved_by</c>: the approver, tied to the
    /// Work IQ principal the approval was given for. When the host connects a different Microsoft account, this
    /// changes, so an approval given for the old account can no longer release a write to the new one; the person
    /// approves again.
    /// </summary>
    string ApprovalActor { get; }

    /// <summary>The principal's Microsoft 365 directory object ID, which a principal Work IQ token must name; empty
    /// when the host has no Work IQ principal (the Work IQ guard refuses such a binding).</summary>
    string PrincipalId { get; }

    /// <summary>The principal's one-to-one chat with the agent, for the unattended principal-chat post; null for none.</summary>
    string? PrincipalChatId { get; }

    /// <summary>Whether <paramref name="senderId"/>, taken from an authenticated message, is the person the agent
    /// works for.</summary>
    bool IsPrincipal(string? senderId);
}

/// <summary>
/// The binding of a host with its own accounts (not an Agent 365 instance): the agent works for one account, whose ID
/// approves its actions. No Python equivalent.
/// </summary>
/// <remarks>The properties have no <c>init</c> accessors, so a <c>with</c> expression cannot produce an unvalidated
/// copy.</remarks>
public sealed record AccountBinding : IAgentBinding
{
    /// <param name="account">The private-state account key, chosen by the host (for example <c>alex:</c> and the
    /// account ID).</param>
    /// <param name="approverId">The account ID of the person the agent works for, from a verified token.</param>
    /// <param name="agentUserId">The agent's own sender ID.</param>
    /// <param name="principalId">The directory object ID of the Microsoft account the person connected for Work IQ;
    /// null or empty when none is connected.</param>
    /// <param name="principalChatId">The person's one-to-one chat with the agent in Teams, when one was recorded.</param>
    /// <exception cref="BindingException">An identifier is missing or malformed, or the approver is the agent itself.</exception>
    public AccountBinding(string account, string approverId, string agentUserId, string? principalId = null, string? principalChatId = null)
    {
        Account = OpaqueIdentifier.Check("account", account);
        ApproverId = OpaqueIdentifier.Check("approver_id", approverId);
        AgentUserId = OpaqueIdentifier.Check("agent_user_id", agentUserId);
        PrincipalId = string.IsNullOrEmpty(principalId) ? "" : OpaqueIdentifier.Check("principal_id", principalId);
        if (principalChatId is not null)
        {
            OpaqueIdentifier.Check("principal_chat_id", principalChatId);
        }

        PrincipalChatId = principalChatId;
        if (string.Equals(ApproverId, AgentUserId, StringComparison.Ordinal))
        {
            throw new BindingException("the approver cannot be the agent's own user account");
        }
    }

    public string Account { get; }

    public string ApproverId { get; }

    public string AgentUserId { get; }

    public string PrincipalId { get; }

    public string? PrincipalChatId { get; }

    /// <summary>The account ID alone while no Microsoft account is connected; otherwise the account ID and the connected
    /// principal (<c>account/principal</c>), so a reconnect to another Microsoft account voids the approvals given before
    /// it.</summary>
    public string ApprovalActor => PrincipalId.Length == 0 ? ApproverId : ApproverId + "/" + PrincipalId;

    /// <summary>Authority comes from the verified account ID, never a name or header.</summary>
    public bool IsPrincipal(string? senderId) => senderId is not null && string.Equals(senderId, ApproverId, StringComparison.Ordinal);
}
