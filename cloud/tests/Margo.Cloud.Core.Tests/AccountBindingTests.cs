using Xunit;

namespace Margo.Cloud.Core.Tests;

/// <summary>The binding of a host with its own accounts. Not in Python.</summary>
public sealed class AccountBindingTests
{
    [Fact]
    public void The_account_approves_and_is_the_principal_while_Work_IQ_uses_the_connected_account()
    {
        var binding = new AccountBinding("alex:account-1", "account-1", "alex-user-1", "principal-1", "chat-1");
        Assert.Equal(("alex:account-1", "account-1", "principal-1", "chat-1"), (binding.Account, binding.ApproverId, binding.PrincipalId, binding.PrincipalChatId));
        Assert.True(binding.IsPrincipal("account-1"));
        Assert.False(binding.IsPrincipal("principal-1"));
        Assert.False(binding.IsPrincipal(null));
    }

    [Fact]
    public void Without_a_connected_account_there_is_no_Work_IQ_principal()
    {
        Assert.Equal("", new AccountBinding("alex:account-1", "account-1", "alex-user-1").PrincipalId);
        Assert.Equal("", new AccountBinding("alex:account-1", "account-1", "alex-user-1", "").PrincipalId);
    }

    [Theory]
    [InlineData("", "account-1", "alex-user-1", null)]
    [InlineData("alex:account-1", "account 1", "alex-user-1", null)]
    [InlineData("alex:account-1", "account-1", "", null)]
    [InlineData("alex:account-1", "account-1", "alex-user-1", "principal/1")]
    [InlineData("alex:account-1", "alex-user-1", "alex-user-1", null)]
    public void Malformed_or_self_approving_bindings_are_refused(string account, string approver, string agent, string? principal)
    {
        Assert.Throws<BindingException>(() => new AccountBinding(account, approver, agent, principal));
    }

    [Fact]
    public void An_instance_binding_is_approved_by_its_manager()
    {
        var binding = new InstanceBinding("agent-identity-1", "margo-user-1", "principal-1");
        Assert.Equal(binding.PrincipalId, binding.ApproverId);
        Assert.Equal(binding.PrincipalId, binding.ApprovalActor);
    }

    [Fact]
    public void An_approval_is_tied_to_the_connected_Microsoft_account()
    {
        Assert.Equal("account-1", new AccountBinding("alex:account-1", "account-1", "alex-user-1").ApprovalActor);
        Assert.Equal("account-1/principal-1", new AccountBinding("alex:account-1", "account-1", "alex-user-1", "principal-1").ApprovalActor);
        Assert.NotEqual(new AccountBinding("alex:account-1", "account-1", "alex-user-1", "principal-1").ApprovalActor,
                        new AccountBinding("alex:account-1", "account-1", "alex-user-1", "principal-2").ApprovalActor);
    }
}
