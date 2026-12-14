namespace AutoStaircase;

internal enum SupplyPurpose { Healing, BeforeRisk, Remedy, FoodBuff, DrinkBuff }

internal interface IDailyActions
{
    bool TryHeal();
    bool TryIntercept();
    bool TryDefend();
    bool TryRemedy();
    bool TryBuff(bool drink);
}

internal readonly record struct DailyPolicy(
    bool SelfDefense, bool Healing, bool FoodBuff, bool DrinkBuff, bool DebuffRemedy, bool ProjectileDefense)
{
    internal bool Enabled => SelfDefense || Healing || FoodBuff || DrinkBuff || DebuffRemedy || ProjectileDefense;

    internal bool Allows(SupplyPurpose purpose) => purpose switch
    {
        SupplyPurpose.Healing => Healing,
        SupplyPurpose.Remedy => DebuffRemedy,
        SupplyPurpose.FoodBuff => FoodBuff,
        SupplyPurpose.DrinkBuff => DrinkBuff,
        _ => false
    };

    // Every action here locks the player's movement or item slot. Never queue a request across ticks.
    internal bool TryAct<T>(T actions, bool manualInput, bool canEat, bool lowHealth, bool nauseated)
        where T : struct, IDailyActions
    {
        if (manualInput)
            return false;

        return (Healing && lowHealth && canEat && actions.TryHeal())
            || (ProjectileDefense && actions.TryIntercept())
            || (SelfDefense && actions.TryDefend())
            || (DebuffRemedy && nauseated && canEat && actions.TryRemedy())
            || (FoodBuff && canEat && actions.TryBuff(drink: false))
            || (DrinkBuff && canEat && actions.TryBuff(drink: true));
    }
}
