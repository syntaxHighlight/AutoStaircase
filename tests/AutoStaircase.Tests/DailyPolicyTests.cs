using System.Collections.Generic;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class DailyPolicyTests
{
    private static readonly DailyPolicy All = new(true, true, true, true, true, true);

    private readonly struct Actions(List<string> calls, string? available) : IDailyActions
    {
        private bool Attempt(string name)
        {
            calls.Add(name);
            return available == name;
        }

        public bool TryHeal() => Attempt("heal");
        public bool TryDefend() => Attempt("defend");
        public bool TryIntercept() => Attempt("intercept");
        public bool TryRemedy() => Attempt("remedy");
        public bool TryBuff(bool drink) => Attempt(drink ? "drink" : "food");
    }

    [Fact]
    public void DisabledPolicyDoesNothing()
    {
        List<string> calls = [];
        Assert.False(default(DailyPolicy).Enabled);
        Assert.False(default(DailyPolicy).TryAct(new Actions(calls, null), false, true, true, true));
        Assert.Empty(calls);
    }

    [Fact]
    public void SwitchesDoNotEnableOtherAssistsEvenIfSupplyIsMissing()
    {
        DailyPolicy off = default;
        foreach (var (policy, expected) in new[]
        {
            (off with { Healing = true }, "heal"),
            (off with { SelfDefense = true }, "defend"),
            (off with { ProjectileDefense = true }, "intercept"),
            (off with { DebuffRemedy = true }, "remedy"),
            (off with { FoodBuff = true }, "food"),
            (off with { DrinkBuff = true }, "drink")
        })
        {
            List<string> calls = [];
            Assert.True(policy.Enabled);
            Assert.False(policy.TryAct(new Actions(calls, null), false, true, true, true));
            Assert.Equal(expected, Assert.Single(calls));
        }
    }

    [Fact]
    public void OnlyTheInitiatingAssistCanContinueItsQuestion()
    {
        DailyPolicy off = default;
        foreach (var (only, purpose) in new[]
        {
            (off with { Healing = true }, SupplyPurpose.Healing),
            (off with { DebuffRemedy = true }, SupplyPurpose.Remedy),
            (off with { FoodBuff = true }, SupplyPurpose.FoodBuff),
            (off with { DrinkBuff = true }, SupplyPurpose.DrinkBuff)
        })
        {
            foreach (var pending in System.Enum.GetValues<SupplyPurpose>())
                Assert.Equal(pending == purpose, only.Allows(pending));
            Assert.False(off.Allows(purpose));
            Assert.True(All.Allows(purpose));
        }
        Assert.False(All.Allows(SupplyPurpose.BeforeRisk));
    }

    [Fact]
    public void ManualControlYieldsThenReevaluatesAndCommitsAtMostOneAction()
    {
        List<string> calls = [];
        var actions = new Actions(calls, "intercept");
        Assert.False(All.TryAct(actions, true, true, true, true));
        Assert.Empty(calls);
        Assert.True(All.TryAct(actions, false, true, true, true));
        Assert.Equal(new[] { "heal", "intercept" }, calls);
    }

    [Fact]
    public void FoodRestrictionStillAllowsCombat()
    {
        List<string> calls = [];
        Assert.False(All.TryAct(new Actions(calls, null), false, false, true, true));
        Assert.Equal(new[] { "intercept", "defend" }, calls);
    }

    [Fact]
    public void MissingFoodFallsThroughToDrinkWithoutUnneededRemedyOrHealing()
    {
        List<string> calls = [];
        Assert.True(All.TryAct(new Actions(calls, "drink"), false, true, false, false));
        Assert.Equal(new[] { "intercept", "defend", "food", "drink" }, calls);
    }
}
