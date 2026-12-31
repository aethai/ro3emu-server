using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class MapTests
{
    private long MergedKillReceiptCount(string kind)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM operation_receipt WHERE command_kind=$kind";
        command.Parameters.AddWithValue("$kind", kind);
        return (long)command.ExecuteScalar()!;
    }

    private long MergedMvpSourceCount()
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM mvp_settlement WHERE cfg_id=1";
        return (long)command.ExecuteScalar()!;
    }

    private MonsterUnit MergedBoss(long uid) => _app.Services.GetRequiredService<World>()
        .AllUnits().OfType<MonsterUnit>().Single(m => m.Uid == uid);

    private async Task WaitMergedBossAsync(long uid, Func<MonsterUnit, bool> ready)
    {
        var loop = _app.Services.GetRequiredService<GameLoop>();
        var until = DateTime.UtcNow + Wait;
        while (!await loop.InvokeAsync(() => Task.FromResult(ready(MergedBoss(uid)))))
        {
            if (DateTime.UtcNow >= until) throw new TimeoutException("MVP did not reach the expected death barrier.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Stage E1.5: an MVP's kill settles on its map's loop. Its keys (the line, the settlement, line 1's catalog row) are
    /// that map's; the cooldown every line raises is a commutative maximum without a world key.
    /// </summary>
    [ClientDataFact]
    public async Task AnMvpKillSettlesOnItsMapsLoop()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        _mapLoops = 2;
        await InitializeAsync();
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var loop = _app.Services.GetRequiredService<GameLoop>();
            var shards = _app.Services.GetRequiredService<LoopShards>();
            var session = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null);
            Assert.NotEqual(LoopShards.World, await loop.InvokeAsync(() => Task.FromResult(shards.ShardOf(session))));
            await SwingWait.UntilDoneAsync(loop, session, uid);
            await loop.InvokeAsync(() => { shards.Reset(); return Task.CompletedTask; });
            await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            await Next(alice, MvpService.DeadNotify, MVPDeadNotify.Parser);
            await WaitMergedBossAsync(uid, m => m.Dead);
            Assert.Equal(1, MergedMvpSourceCount());
            var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot(400));
            Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
            Assert.True(snapshot.GetProperty("touches").GetInt64() > 0);
            // A key on the wrong scene counts as reserve-map, one without a (placed) scene as reserve-world.
            Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"),
                o => o.StartsWith("reserve-world", StringComparison.Ordinal) || o.StartsWith("reserve-map", StringComparison.Ordinal));
        }
    }

    /// <summary>Maximus7134: the participant list lives until the respawn, so a player who hit the MVP and left its map was
    /// still rewarded. Bob's hit is recorded while he stands elsewhere; Alice's kill pays only her.</summary>
    [ClientDataFact]
    public async Task AnMvpKillRewardsOnlyParticipantsOnItsMap()
    {
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            await using var bob = await InWorld("Bob");
            var loop = _app.Services.GetRequiredService<GameLoop>();
            var sessions = _app.Services.GetRequiredService<SessionRegistry>();
            var a = sessions.All().Single(s => s.Account == alice.Account && s.Role != null);
            var b = sessions.All().Single(s => s.Account == bob.Account && s.Role != null);
            await loop.InvokeAsync(async () =>
            {
                var boss = _app.Services.GetRequiredService<World>().AllUnits().OfType<MonsterUnit>().Single(m => m.Uid == uid);
                Assert.NotEqual(boss.WorldScene, b.WorldScene);
                await _app.Services.GetRequiredService<CombatService>().EventDamageRecorded.InvokeAsync(b, boss, 100);
            });
            await SwingWait.UntilDoneAsync(loop, a, uid);
            await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            var result = await Next(alice, MvpService.ResultNtf, MVPResultNtf.Parser);
            Assert.Contains(result.Awards, x => x.Tp == MVP_AWARD_TYPE.Join);
            // The settlement commits every participant's award obligation before any result goes out.
            using var db = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")}");
            db.Open();
            using var owed = db.CreateCommand();
            owed.CommandText = "SELECT count(*) FROM mvp_award_obligation WHERE player_id=$role";
            owed.Parameters.AddWithValue("$role", b.Role!.Id);
            Assert.Equal(0L, (long)owed.ExecuteScalar()!);
            Assert.DoesNotContain(bob.Inbox.Snapshot(), e => e.IsGame(MvpService.ResultNtf));
        }
    }

    /// <summary>Stage E1.5: a boss's cast (its chant, cooldown, field and hits) is its map's work, on that map's loop.</summary>
    [ClientDataFact]
    public async Task ABossCastRunsOnItsMapsLoop()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        _mapLoops = 2;
        await InitializeAsync();
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var loop = _app.Services.GetRequiredService<GameLoop>();
            var shards = _app.Services.GetRequiredService<LoopShards>();
            var boss = MergedBoss(uid);
            var session = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null);
            Assert.NotEqual(LoopShards.World, await loop.InvokeAsync(() => Task.FromResult(shards.ShardOf(boss.WorldScene))));
            await loop.InvokeAsync(() => { shards.Reset(); return Task.CompletedTask; });
            // One of Angeling's set, forced from the world's loop (as a raid trial's or a GM's cast may be).
            int skill = boss.Template.Skills!.Skills[0].Id;
            string said = await loop.InvokeAsync(() => Task.FromResult(
                _app.Services.GetRequiredService<MonsterService>().GmCastBossSkill(boss, session, skill)));
            Assert.Contains("casts", said);
            // The cast reached the player (its target session is set as it starts).
            await WaitMergedBossAsync(uid, m => m.BossSkills?.ActiveSession != 0);
            long until = await loop.InvokeAsync(() => Task.FromResult(boss.BusyUntilMs));
            await WaitMergedBossAsync(uid, _ => loop.NowMs > until);
            var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(await loop.InvokeAsync(() => Task.FromResult(shards.Snapshot(400))));
            Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"),
                o => o.Contains("boss skill", StringComparison.Ordinal));
        }
    }

    [ClientDataFact]
    public async Task MvpSettlementAndDeliveryReadRevisionsOffTheMapLoop()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        _mapLoops = 2;
        await InitializeAsync();
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            await using var bob = await InWorld("Bob");
            await Gm("bob", "!lvl 99");
            await Gm("bob", "!mvp goto 1");
            await FollowSceneChange(bob);
            var loop = _app.Services.GetRequiredService<GameLoop>();
            var sessions = _app.Services.GetRequiredService<SessionRegistry>();
            var a = sessions.All().Single(s => s.Account == alice.Account && s.Role != null);
            var b = sessions.All().Single(s => s.Account == bob.Account && s.Role != null);
            await loop.InvokeAsync(async () =>
            {
                var boss = MergedBoss(uid);
                Assert.Equal(boss.WorldScene, b.WorldScene);
                await _app.Services.GetRequiredService<CombatService>().EventDamageRecorded.InvokeAsync(b, boss, 100);
            });
            await SwingWait.UntilDoneAsync(loop, a, uid);
            var access = _app.Services.GetRequiredService<AccountStore>().AccessMetrics;
            const string label = "R owner/read-revision";
            long before = access.LoopWaitCounts().GetValueOrDefault(label);
            await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            var first = await Next(alice, MvpService.ResultNtf, MVPResultNtf.Parser);
            var second = await Next(bob, MvpService.ResultNtf, MVPResultNtf.Parser);
            Assert.Equal((long)alice.Self!.Uuid, first.PlayerInfo.PlayerId);
            Assert.Equal((long)bob.Self!.Uuid, second.PlayerInfo.PlayerId);
            Assert.Equal(1, MergedMvpSourceCount());
            Assert.Equal(0, access.LoopWaitCounts().GetValueOrDefault(label) - before);
        }
    }

    [ClientDataFact]
    public async Task MergedMvpDeathCommitsEventAndOrdinaryRewardOnce()
    {
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var reward = _app.Services.GetRequiredService<RewardService>();
            var combat = _app.Services.GetRequiredService<CombatService>();
            reward.ResolveKillForTest = (_, _) => ([(1, 7)], 0, 0);
            long role = (long)alice.Self!.Uuid;
            var roles = _app.Services.GetRequiredService<RoleStore>();
            long before = roles.LoadProgress(role).Currency.GetValueOrDefault(1);
            var phases = new List<string>();
            var finalized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<GameSession, MonsterUnit, long, Task> damage = (_, m, _) =>
            { if (m.Uid == uid) phases.Add("damage"); return Task.CompletedTask; };
            Func<GameSession, MonsterUnit, long, Task> eventBarrier = (_, m, _) =>
            { if (m.Uid == uid) phases.Add("event"); return Task.CompletedTask; };
            Func<GameSession, MonsterUnit, Task> rewardBarrier = (_, m) =>
            { if (m.Uid == uid) phases.Add("reward"); return Task.CompletedTask; };
            Func<GameSession, MonsterUnit, Task> published = (_, m) =>
            { if (m.Uid == uid) phases.Add("published"); return Task.CompletedTask; };
            Func<MonsterUnit, Task> finalizer = m =>
            { if (m.Uid == uid) { phases.Add("finalized"); finalized.TrySetResult(); } return Task.CompletedTask; };
            using var damageSub = combat.EventDamageRecorded.Subscribe(damage);
            using var eventSub = combat.BeforeLethalPublication.Subscribe(eventBarrier);
            using var rewardSub = combat.BeforeKilled.Subscribe(rewardBarrier);
            using var publishedSub = combat.Killed.Subscribe(published);
            using var finalizerSub = combat.AfterLethalPublication.Subscribe(finalizer);
            try
            {
                await SwingWait.UntilDoneAsync(_app.Services.GetRequiredService<GameLoop>(), _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null), uid);
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
                await Next(alice, MvpService.DeadNotify, MVPDeadNotify.Parser);
                await finalized.Task.WaitAsync(Wait);
                await WaitMergedBossAsync(uid, m => m.Dead);
                Assert.Equal(new[] { "damage", "event", "reward", "published", "finalized" }, phases);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(1, MergedKillReceiptCount("event/mvp-settlement"));
                Assert.Equal(1, MergedKillReceiptCount("monster-kill"));
                Assert.Equal(before + 7, roles.LoadProgress(role).Currency.GetValueOrDefault(1));
            }
            finally
            {
                reward.ResolveKillForTest = null;
            }
        }
    }

    [ClientDataFact]
    public async Task MergedMvpOrdinaryRewardRefusalWithholdsLethalPublication()
    {
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var reward = _app.Services.GetRequiredService<RewardService>();
            var accounts = _app.Services.GetRequiredService<AccountStore>();
            reward.ResolveKillForTest = (_, _) => ([(1, 7)], 0, 0);
            long role = (long)alice.Self!.Uuid;
            var roles = _app.Services.GetRequiredService<RoleStore>();
            long before = roles.LoadProgress(role).Currency.GetValueOrDefault(1);
            var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            accounts.BeforeOwnedCommitForTest = label =>
            {
                if (label != "economy/monster-kill") return Task.CompletedTask;
                refused.TrySetResult();
                throw new IOException("Refuse the ordinary kill before commit.");
            };
            try
            {
                await SwingWait.UntilDoneAsync(_app.Services.GetRequiredService<GameLoop>(), _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null), uid);
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
                await refused.Task.WaitAsync(Wait);
                await WaitMergedBossAsync(uid, m => m.Hp == 1);
                Assert.False(MergedBoss(uid).Dead);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(1, MergedKillReceiptCount("event/mvp-settlement"));
                Assert.Equal(0, MergedKillReceiptCount("monster-kill"));
                Assert.DoesNotContain(alice.Inbox.Snapshot(), e => e.IsGame(CombatService.SkillHit)
                    && SkillHitInfo.Parser.ParseFrom(e.Body).Dsts.Any(d => d.DstID == uid && d.IsDead));
                // The basic attack goes on swinging at the boss the refusal left at 1 HP: under load its next swing began
                // between SwingWait and the retry below (3005 SkillBusy). Stop it while the refusal still holds, so the
                // retry is this test's own cast.
                await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
                {
                    var player = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null);
                    player.Attack = null;
                    if (player.SkillCast is { } cast) cast.Cancelled = true;
                    return Task.CompletedTask;
                });
                accounts.BeforeOwnedCommitForTest = null;
                await SwingWait.UntilDoneAsync(_app.Services.GetRequiredService<GameLoop>(), _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null), uid);
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
                await Next(alice, MvpService.DeadNotify, MVPDeadNotify.Parser);
                await WaitMergedBossAsync(uid, m => m.Dead);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(1, MergedKillReceiptCount("event/mvp-settlement"));
                Assert.Equal(1, MergedKillReceiptCount("monster-kill"));
                Assert.Equal(before + 7, roles.LoadProgress(role).Currency.GetValueOrDefault(1));
            }
            finally { accounts.BeforeOwnedCommitForTest = null; reward.ResolveKillForTest = null; }
        }
    }

    [ClientDataFact]
    public async Task MergedMvpLostOrdinaryRewardAcknowledgementKeepsSinglePayment()
    {
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var reward = _app.Services.GetRequiredService<RewardService>();
            var accounts = _app.Services.GetRequiredService<AccountStore>();
            reward.ResolveKillForTest = (_, _) => ([(1, 7)], 0, 0);
            long role = (long)alice.Self!.Uuid;
            var roles = _app.Services.GetRequiredService<RoleStore>();
            long before = roles.LoadProgress(role).Currency.GetValueOrDefault(1);
            int injected = 0;
            accounts.AfterWriterCommitForTest = label =>
            {
                if (label == "economy/monster-kill" && Interlocked.Increment(ref injected) == 1)
                    throw new IOException("Lose the committed ordinary reward acknowledgement.");
            };
            try
            {
                await SwingWait.UntilDoneAsync(_app.Services.GetRequiredService<GameLoop>(), _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null), uid);
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
                await WaitMergedBossAsync(uid, m => m.Dead);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(1, MergedKillReceiptCount("event/mvp-settlement"));
                Assert.Equal(1, MergedKillReceiptCount("monster-kill"));
                Assert.Equal(1, injected);
                Assert.Equal(before + 7, roles.LoadProgress(role).Currency.GetValueOrDefault(1));
            }
            finally { accounts.AfterWriterCommitForTest = null; reward.ResolveKillForTest = null; }
        }
    }

    [ClientDataFact]
    public async Task MergedMvpUnknownEventThenOrdinaryRefusalRetriesWithoutHpOrSourceDrift()
    {
        var (alice, uid) = await ReadySoloMvpAsync();
        await using (alice)
        {
            var mvp = _app.Services.GetRequiredService<MvpService>();
            var reward = _app.Services.GetRequiredService<RewardService>();
            var accounts = _app.Services.GetRequiredService<AccountStore>();
            reward.ResolveKillForTest = (_, _) => ([(1, 7)], 0, 0);
            var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int probes = 0, rewardAttempts = 0;
            mvp.AfterSettlementCommitForTest = _ =>
            {
                // The basic attack repeats after a refused reward restores the boss to 1 HP.
                // Keep this fixture on the retained source rather than landing a second cast.
                var player = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == "alice");
                player.Attack = null;
                if (player.SkillCast is { } cast) cast.Cancelled = true;
                return Task.FromException(new IOException("Lose MVP settlement acknowledgement."));
            };
            mvp.BeforeSettlementProbeForTest = _ =>
            {
                int n = Interlocked.Increment(ref probes);
                if (n == 1) return Task.FromException(new IOException("First MVP source probe unavailable."));
                if (n == 3) { retryEntered.TrySetResult(); return releaseRetry.Task; }
                return Task.CompletedTask;
            };
            accounts.BeforeOwnedCommitForTest = label =>
            {
                if (label != "economy/monster-kill") return Task.CompletedTask;
                if (Interlocked.Increment(ref rewardAttempts) == 1)
                    FixtureSql.Execute(accounts, "CREATE TRIGGER merged_kill_fail BEFORE INSERT ON economy_entry BEGIN SELECT RAISE(ABORT,'merged kill refusal'); END");
                else FixtureSql.Execute(accounts, "DROP TRIGGER IF EXISTS merged_kill_fail");
                return Task.CompletedTask;
            };
            try
            {
                await SwingWait.UntilDoneAsync(_app.Services.GetRequiredService<GameLoop>(), _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == alice.Account && s.Role != null), uid);
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
                await retryEntered.Task.WaitAsync(Wait);
                Assert.Equal(1, MergedBoss(uid).Hp);
                Assert.False(MergedBoss(uid).Dead);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(0, MergedKillReceiptCount("monster-kill"));
                releaseRetry.TrySetResult();
                await WaitMergedBossAsync(uid, m => m.Dead);
                Assert.Equal(0, MergedBoss(uid).Hp);
                Assert.Equal(2, rewardAttempts);
                Assert.Equal(1, MergedMvpSourceCount());
                Assert.Equal(1, MergedKillReceiptCount("event/mvp-settlement"));
                Assert.Equal(1, MergedKillReceiptCount("monster-kill"));
            }
            finally
            {
                releaseRetry.TrySetResult();
                accounts.BeforeOwnedCommitForTest = null;
                if (rewardAttempts == 1) FixtureSql.Execute(accounts, "DROP TRIGGER IF EXISTS merged_kill_fail");
                mvp.AfterSettlementCommitForTest = null;
                mvp.BeforeSettlementProbeForTest = null;
                reward.ResolveKillForTest = null;
            }
        }
    }
}
