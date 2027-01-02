using ExitLink.Application.IpPool;
using ExitLink.Domain;
using ExitLink.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class InventoryPolicyTests
{
    [Fact]
    public void SnapshotEvaluatesOnlyTheThreeFixedInputsAndNeverCallsTheRuleDuringImports()
    {
        var inputs = new List<bool?>();
        var policy = Wrap(value =>
        {
            inputs.Add(value);
            return value == true ? AccountOwnership.Owned : AccountOwnership.Unknown;
        });
        Assert.Equal(3, inputs.Count);
        Assert.Contains(null, inputs);
        Assert.Contains(true, inputs);
        Assert.Contains(false, inputs);
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(AccountOwnership.Owned, policy.Classify(true));
            Assert.Equal(AccountOwnership.Unknown, policy.Classify(false));
            Assert.Equal(AccountOwnership.Unknown, policy.Classify(null));
        }
        Assert.Equal(3, inputs.Count);
    }

    [Theory]
    [InlineData(null, AccountOwnership.External)]
    [InlineData(true, AccountOwnership.External)]
    [InlineData(false, AccountOwnership.Owned)]
    [InlineData(false, (AccountOwnership)999)]
    public void InvalidRuleRejectsWholeTable(bool? invalidInput, AccountOwnership badResult)
    {
        var policy = Wrap(value => value == invalidInput ? badResult : AccountOwnership.Unknown);
        AssertBuiltIn(policy);
    }

    [Fact]
    public void FailureAtLastDecisionDoesNotLeavePartialPolicy()
    {
        var policy = Wrap(value => value == false ? throw new InvalidOperationException() : AccountOwnership.Unknown);
        AssertBuiltIn(policy);
    }

    [Fact]
    public void CancellationIsNotConvertedToFallback()
    {
        Assert.Throws<OperationCanceledException>(() => Wrap(_ => throw new OperationCanceledException()));
    }

    private static void AssertBuiltIn(IInventoryPolicy policy)
    {
        Assert.Equal(AccountOwnership.Owned, policy.Classify(true));
        Assert.Equal(AccountOwnership.External, policy.Classify(false));
        Assert.Equal(AccountOwnership.Unknown, policy.Classify(null));
    }

    private static IInventoryPolicy Wrap(Func<bool?, AccountOwnership> classify) =>
        new InventoryPolicyAspect(new Rule(classify), NullLogger<InventoryPolicyAspect>.Instance);

    private sealed class Rule(Func<bool?, AccountOwnership> classify) : IInventoryPolicy
    {
        public AccountOwnership Classify(bool? listed) => classify(listed);
    }
}
