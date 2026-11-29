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

    private readonly ConcurrentDictionary<long, byte> _steadyBotRoles = new();
    private long _botWrites;

    /// <summary>A bot role that finished its login: from now on no plan may write it (<see cref="BotWrites"/> counts any).</summary>
    internal void MarkBotSteady(long role) => _steadyBotRoles.TryAdd(role, 0);

    internal void ForgetBot(long role) => _steadyBotRoles.TryRemove(role, out _);

    /// <summary>Plans that wrote a bot role after its login (the bots' no-persistence rule broken somewhere); 0 is right.</summary>
    internal long BotWrites => Interlocked.Read(ref _botWrites);

    private void ObserveBotWrite(DbPlan plan)
    {
        if (_steadyBotRoles.IsEmpty) return;
        foreach (var key in plan.RoleWrites)
        {
            if (!_steadyBotRoles.ContainsKey(key.RoleId)) continue;
            Interlocked.Increment(ref _botWrites);
            if (_log != null) LogBotWrite(_log, plan.Label, key.RoleId);
            return;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plan {Label} writes bot role {Role} after its login; bots persist nothing")]
    private static partial void LogBotWrite(ILogger logger, string label, long role);
}
