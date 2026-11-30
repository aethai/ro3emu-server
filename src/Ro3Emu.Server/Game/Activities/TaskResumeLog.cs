namespace Ro3Emu.Server.Game;

/// <summary>TaskService's log of a solo-world bot's quest resume (TaskService.ResumeForLevel).</summary>
internal static partial class TaskResumeLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "{Name} (level {Level}, rank {Rank}) resumes its quests after {Count} deliveries")]
    internal static partial void Resumed(ILogger logger, string name, int level, int rank, int count);
}

