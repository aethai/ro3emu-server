using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Accounts;

public sealed partial class AccountStore
{
    /// <summary>Accounts of in-process players (Ro3Emu:SoloWorld:Bots) start with this; /sdk/login refuses the prefix.</summary>
    public const string BotAccountPrefix = "bot-";

    /// <summary>Whether a name belongs to the reserved bot accounts (any letter case).</summary>
    public static bool IsBotAccount(string name) => name.StartsWith(BotAccountPrefix, StringComparison.OrdinalIgnoreCase);

    // One credential for every bot account: nobody signs in to them (the prefix is refused), so there is no password
    // worth 100,000 PBKDF2 rounds per account at a realm's first start.
    private readonly Lazy<(byte[] Hash, byte[] Salt)> _botCredential = new(() =>
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return (AccountHash.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), salt), salt);
    });

    /// <summary>Creates a bot account unless it exists; true when it exists afterwards.</summary>
    internal async Task<bool> EnsureBotAccountAsync(string name)
    {
        if (!IsBotAccount(name)) throw new ArgumentException("Not a bot account name.", nameof(name));
        if (await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false) != null) return true;
        var (hash, salt) = _botCredential.Value;
        await WriteAsync<bool>(new AccountRegisterPlan(name, hash, salt, DateTime.UtcNow.ToString("O"))).ConfigureAwait(false);
        return await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false) != null;
    }

    /// <summary>A plan prepared this soon after its bot fell asleep was started while it was awake (a kill's reward after
    /// the last await, a cast that lands): it is the tail of a real action, not a write of a sleeping bot (inferred).</summary>
    internal TimeSpan BotSleepGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Steady bot roles (login done) that are asleep, with the Stopwatch timestamp they fell asleep at; an awake
    /// one holds <see cref="BotAwake"/>.</summary>
    private readonly ConcurrentDictionary<long, long> _steadyBotRoles = new();
    private const long BotAwake = long.MaxValue;
    /// <summary>Asleep since its login, with no grace: it did nothing yet that a write could finish.</summary>
    private const long SteadyAsleep = long.MinValue;
    private long _botWrites;

    /// <summary>
    /// A bot role that finished its login. Bots persist like players while they are awake (a real player is on their map):
    /// the same plans, receipts and revisions. Asleep they do nothing, so no plan may write them (<see cref="BotWrites"/>
    /// counts any). The login's own writes come before this and are not counted.
    /// </summary>
    internal void MarkBotSteady(long role)
    {
        _settlingBots.TryRemove(role, out _);
        _steadyBotRoles.TryAdd(role, SteadyAsleep);
    }

    /// <summary>Bots given a history at this login, with the Stopwatch time of their latest write: the work the history set off
    /// (quest refreshes, reconciles) runs after it, and the login waits for it to go quiet before the bot is steady.</summary>
    private readonly ConcurrentDictionary<long, long> _settlingBots = new();

    internal void MarkBotSettling(long role) => _settlingBots[role] = Stopwatch.GetTimestamp();

    /// <summary>How long since the settling bot's latest write; null when it is not settling.</summary>
    internal TimeSpan? SinceBotWrite(long role) => _settlingBots.TryGetValue(role, out long at) ? Stopwatch.GetElapsedTime(at) : null;

    /// <summary>The bot's map woke (BotBrain): its writes are a player's from now on.</summary>
    internal void MarkBotAwake(long role) => SetBotSleep(role, BotAwake);

    /// <summary>The bot's map fell asleep (BotBrain): after <see cref="BotSleepGrace"/> any write of it is counted.</summary>
    internal void MarkBotAsleep(long role) => SetBotSleep(role, Stopwatch.GetTimestamp());

    /// <summary>Only a steady bot changes: one that logged out meanwhile is not added back.</summary>
    private void SetBotSleep(long role, long value)
    {
        if (_steadyBotRoles.TryGetValue(role, out long prior)) _steadyBotRoles.TryUpdate(role, value, prior);
    }

    internal void ForgetBot(long role) => _steadyBotRoles.TryRemove(role, out _);

    /// <summary>Plans that wrote a sleeping bot role (the bots' persistence rule broken somewhere); 0 is right.</summary>
    internal long BotWrites => Interlocked.Read(ref _botWrites);

    internal void ObserveBotWrite(DbPlan plan)
    {
        if (_steadyBotRoles.IsEmpty && _settlingBots.IsEmpty) return;
        foreach (var key in plan.RoleWrites)
        {
            if (_settlingBots.ContainsKey(key.RoleId)) _settlingBots[key.RoleId] = Stopwatch.GetTimestamp();
            if (!_steadyBotRoles.TryGetValue(key.RoleId, out long asleepSince) || asleepSince == BotAwake ||
                asleepSince != SteadyAsleep && Stopwatch.GetElapsedTime(asleepSince) < BotSleepGrace) continue;
            Interlocked.Increment(ref _botWrites);
            if (_log != null) LogBotWrite(_log, plan.Label, key.RoleId);
            return;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plan {Label} writes bot role {Role} while it sleeps; a sleeping bot persists nothing")]
    private static partial void LogBotWrite(ILogger logger, string label, long role);
}
