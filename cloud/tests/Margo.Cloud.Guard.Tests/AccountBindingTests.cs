using System.Text.Json.Nodes;
using Margo.Cloud.Core;
using Margo.Cloud.State.Core;
using Xunit;
using static Margo.Cloud.Guard.Tests.Fixtures;

namespace Margo.Cloud.Guard.Tests;

/// <summary>
/// The guard under a host with its own accounts (<see cref="AccountBinding"/>): the person who approves is the host's
/// account, and the Work IQ principal is the Microsoft account they connected. Not in Python.
/// </summary>
public sealed class AccountBindingTests
{
    private static readonly JsonObject SendMail = Args("""
        {"tool": "do_action", "arguments": {"actionUrl": "/me/sendMail",
         "jsonBody": "{\"message\": {\"subject\": \"Fictional\", \"toRecipients\": [{\"emailAddress\": {\"address\": \"dana@example.com\"}}]}}"}}
        """);

    private static readonly AccountBinding Account = new("alex:account-1", "account-1", "alex-user-1", "principal-1");

    private readonly FakeTokens _tokens = new(token: subject => subject + "-token");
    private readonly FakeTransport _transport = new("""{"statusCode": 202}""");

    [Theory]
    [InlineData("account-1/principal-1", GuardStatuses.Ok)]
    [InlineData("account-1", GuardStatuses.Refused)]
    [InlineData("principal-1", GuardStatuses.Refused)]
    [InlineData("account-1/principal-2", GuardStatuses.Refused)]
    public async Task Only_the_account_s_own_approval_releases_a_write(string approvedBy, string expected)
    {
        using var desk = ApprovalDesk.Open(Account);
        var (actionId, attemptId) = desk.Started(SendMail, actor: approvedBy);
        var guard = new WorkIQGuard(Account, _tokens, _transport, new LedgerClaimJournal(desk.Ledger), principalAccess: PrincipalAccessModes.Delegation);
        var arguments = PyNode.CopyObject((JsonObject)SendMail["arguments"]!);
        arguments["on_data_of"] = "principal";
        arguments["action_id"] = actionId;
        arguments["attempt_id"] = attemptId;

        var result = await guard.CallAsync("do_action", arguments, RunModes.Attended, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Status);
        if (expected == GuardStatuses.Ok)
        {
            // The connected Microsoft account's mailbox, never the host's account ID.
            Assert.Equal("/users/principal-1/sendMail", PyNode.AsString(Assert.Single(_transport.Calls).Arguments["actionUrl"]));
        }
        else
        {
            Assert.Empty(_transport.Calls);
        }
    }

    [Fact]
    public async Task Connecting_another_Microsoft_account_voids_the_approvals_given_before()
    {
        using var desk = ApprovalDesk.Open(Account);
        var (actionId, attemptId) = desk.Started(SendMail, actor: Account.ApprovalActor);
        var reconnected = new AccountBinding("alex:account-1", "account-1", "alex-user-1", "principal-2");
        var guard = new WorkIQGuard(reconnected, _tokens, _transport, new LedgerClaimJournal(desk.Ledger), principalAccess: PrincipalAccessModes.Delegation);
        var arguments = PyNode.CopyObject((JsonObject)SendMail["arguments"]!);
        arguments["on_data_of"] = "principal";
        arguments["action_id"] = actionId;
        arguments["attempt_id"] = attemptId;

        var result = await guard.CallAsync("do_action", arguments, RunModes.Attended, TestContext.Current.CancellationToken);

        Assert.Equal(GuardStatuses.Refused, result.Status);
        Assert.Empty(_transport.Calls);
    }

    [Fact]
    public void A_binding_without_a_Work_IQ_principal_gets_no_Work_IQ_guard()
    {
        var unconnected = new AccountBinding("alex:account-1", "account-1", "alex-user-1");
        Assert.Throws<GuardConfigException>(() => new WorkIQGuard(unconnected, _tokens, _transport));
    }
}
