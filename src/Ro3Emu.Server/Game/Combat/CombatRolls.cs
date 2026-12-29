using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>Uniform rolls used by <see cref="CombatService"/>; game-loop only, like the service.</summary>
internal class CombatRolls
{
    private readonly Random _random = Random.Shared; // thread-safe: map loops roll on their own threads (E2)
    /// <summary>[0, 1); a roll below the hit rate hits.</summary>
    public virtual double Hit() => _random.NextDouble();
    /// <summary>[0, 1) across DamageFloat [9700, 10300].</summary>
    public virtual double DamageFloat() => _random.NextDouble();
    /// <summary>[0, 1); a roll below the crit chance crits.</summary>
    public virtual double Crit() => _random.NextDouble();

    /// <summary>Only roll cri_double (254) after a critical hit. (inferred) Keep normal CRIT DMG scaling:
    /// the tooltip names CRIT DMG but does not specify another damage multiplier.</summary>
    internal DamageHitResult CriticalResult(long doubleChance) =>
        doubleChance > 0 && Crit() < doubleChance / 10000.0 ? DamageHitResult.DoubleCritical : DamageHitResult.Critical;

    /// <summary>[0, max) for per-mille style procs.</summary>
    public virtual int Proc(int max) => _random.Next(max);
}
