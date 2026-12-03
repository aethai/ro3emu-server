using System.Text.Json;
using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A session's quests and their runtime state (which holds the cut-scene flag) changed on copies: the copies are the
/// session's only while a synchronous change runs (no other loop work can run then), and become its state again only once
/// stored (commit before state).
/// </summary>
internal sealed class DetachedTaskBook(DBTaskInfo tasks, TaskRuntimeState runtime, DBTaskInfo replaced)
{
    internal DBTaskInfo Tasks { get; } = tasks;
    internal TaskRuntimeState Runtime { get; } = runtime;

    /// <summary>Runs <paramref name="change"/> on copies of the session's quests and runtime and puts the session's own
    /// back; null when it changed nothing.</summary>
    internal static DetachedTaskBook? Change(GameSession session, Func<bool> change)
    {
        var tasks = session.Tasks!;
        var runtime = session.Activities.TaskRuntime;
        long cutSceneSince = session.Activities.CutSceneSinceMs; // a cut scene entered on the copy has not started yet
        var tasksCopy = tasks.Clone();
        var runtimeCopy = JsonSerializer.Deserialize<TaskRuntimeState>(JsonSerializer.SerializeToUtf8Bytes(runtime))!;
        bool changed;
        session.Tasks = tasksCopy;
        session.Activities.TaskRuntime = runtimeCopy;
        try { changed = change(); }
        finally
        {
            session.Tasks = tasks;
            session.Activities.TaskRuntime = runtime;
            session.Activities.CutSceneSinceMs = cutSceneSince;
        }
        return changed ? new DetachedTaskBook(tasksCopy, runtimeCopy, tasks) : null;
    }

    /// <summary>After the copies were stored: they become the session's state, unless its quests were replaced meanwhile.</summary>
    internal bool Install(GameSession session)
    {
        if (!ReferenceEquals(session.Tasks, replaced)) return false;
        bool wasInCutScene = session.Activities.InCutScene, inCutScene = Runtime.InCutScene;
        // A cut scene the copy entered starts now, when it becomes visible (its protection runs from here).
        if (inCutScene && !wasInCutScene) Runtime.InCutScene = false;
        session.Tasks = Tasks;
        session.Activities.TaskRuntime = Runtime;
        session.Activities.InCutScene = inCutScene;
        return true;
    }
}
