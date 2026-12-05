using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Persistence;

namespace Ro3Emu.Tests;

public sealed class LazyRolePartTests
{
    private sealed class Part() : LazyRolePart(new GameLoop(NullLogger<GameLoop>.Instance), null!, NullLogger.Instance)
    {
        private readonly Dictionary<GameSession, State> _states = new(ReferenceEqualityComparer.Instance);
        protected override string RevisionPart => "test";
        protected override State? Get(GameSession s) => _states.GetValueOrDefault(s);
        protected override void Set(GameSession s, State state) => _states[s] = state;
        protected override bool Eligible(GameSession s) => true;
        protected override Func<long, long, long, Task<bool>> Capture(GameSession s) => (_, _, _) => Task.FromResult(true);
    }

    [Fact]
    public void AnOutsideWriteCleansOnlyTheVersionItCaptured()
    {
        var part = new Part();
        var s = new GameSession(null!, null!);
        part.MarkDirty(s, urgent: false);
        long first = part.Version(s);
        long capturedAt = Stopwatch.GetTimestamp();
        part.MarkDirty(s, urgent: false);

        part.PersistedUpTo(s, first, capturedAt);
        Assert.True(part.IsDirty(s)); // the second change was not in the write

        part.PersistedUpTo(s, part.Version(s), Stopwatch.GetTimestamp());
        Assert.False(part.IsDirty(s));
        part.PersistedUpTo(s, first, capturedAt); // an older acknowledgement changes nothing
        Assert.False(part.IsDirty(s));

        part.MarkDirty(s, urgent: false);
        Assert.True(part.IsDirty(s));
    }
}
