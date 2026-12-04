using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>Writes a role's quests and their runtime for <see cref="TaskService"/>.</summary>
internal sealed class TaskBookSaves(TaskService tasks, RoleStore roles)
{
    /// <summary>Persists non-reward progress. Deliveries use the atomic award boundary instead; its SQL check
    /// compares the stored quests (CharacterService.StageAwardGrants), so a skipped derived change is safe there.
    /// The write runs on the writer thread and the caller awaits it before it replies (A6: a synchronous write per player
    /// stalled the loop at the daily reset); the caller holds the task gate, whose role reservation keeps the role's
    /// other writers out until it has committed.</summary>
    internal Task SaveAsync(GameSession session)
    {
        if (session.Role is not { } role || session.Tasks == null) return Task.CompletedTask;
        byte[] quests = session.Tasks.ToByteArray();
        return roles.SaveTaskBlobsAsync(role.Id, OnlyDerivedProgressChanged(session, role.Id, quests) ? null : quests,
            JsonSerializer.SerializeToUtf8Bytes(session.Activities.TaskRuntime));
    }

    /// <summary>
    /// Targets that TaskService.EvaluatePassive reads from the role's own state, and the Running/Finished status
    /// that follows from them, are not progress of their own: every login evaluates them again before the first
    /// sync. When they are the only difference from the stored quests, nothing is written. A minute of Bonus Time
    /// (106901) otherwise rewrote the quest blob on the loop at the next kill's settlement (#484). Server-side
    /// persistence of these values is not observable in the client (inferred). Only stored bytes known without a
    /// SQL read are compared; otherwise the save writes as before.
    /// </summary>
    private bool OnlyDerivedProgressChanged(GameSession session, long role, byte[] quests)
    {
        if (!roles.TryKnownTasks(role, out var stored) || stored == null || stored.AsSpan().SequenceEqual(quests)) return false;
        var before = DBTaskInfo.Parser.ParseFrom(stored);
        var after = DBTaskInfo.Parser.ParseFrom(quests);
        WithoutDerivedProgress(session, before);
        WithoutDerivedProgress(session, after);
        return before.Equals(after);
    }

    private void WithoutDerivedProgress(GameSession session, DBTaskInfo book)
    {
        foreach (var info in book.Infos.Values.Where(i => i.Status is TaskState.Running or TaskState.Finish))
        {
            info.Status = TaskState.Running;
            if (!tasks.Defs().TryGetValue(info.TaskId, out var def)) continue;
            for (int i = 0; i < def.Targets.Length && i < info.CompleteNum.Count; i++)
                if (tasks.Derived(session, def, def.Targets[i])) info.CompleteNum[i] = 0;
        }
    }
}
