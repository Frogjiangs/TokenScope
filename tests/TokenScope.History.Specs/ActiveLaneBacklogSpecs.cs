using TokenScope.Core.History;

// Review N-1: two sessions that were both read to the end and then both appended. After the first
// is taken, the second is still waiting; the scheduler must see that as a backlog, or every file
// pays the two-second settle time meant for a single writer.
internal static class ActiveLaneBacklogSpecs
{
    public static Task SignalledFilesAreBacklogAsync()
    {
        var directory = Directory.CreateTempSubdirectory("tokenscope-active-lane-").FullName;
        try
        {
            var first = new FileInfo(Path.Combine(directory, "rollout-a.jsonl"));
            var second = new FileInfo(Path.Combine(directory, "rollout-b.jsonl"));
            File.WriteAllText(first.FullName, "{}\n");
            File.WriteAllText(second.FullName, "{}\n");
            var lane = new ActiveHistoryLane();
            var complete = new ActiveFileProgress(Length: 3, Offset: 3, Reason: null, Complete: true);
            lane.Record(first, complete);
            lane.Record(second, complete);
            Expect(!lane.CanContinue && !lane.HasWork, "two completely read files must leave no backlog");

            lane.Notify(first.FullName);
            lane.Notify(second.FullName);
            Expect(lane.CanContinue, "pending signals must count as backlog");
            var taken = lane.Take();
            Expect(taken is not null, "a signalled file must be taken");
            Expect(lane.CanContinue,
                "the other signalled file must count as backlog although its last read was complete");
            lane.Record(new FileInfo(taken!), complete);
            Expect(lane.CanContinue, "recording the first file must not clear the other's backlog");
            var other = lane.Take();
            Expect(other is not null && !string.Equals(other, taken, StringComparison.OrdinalIgnoreCase),
                "the second take must return the other file");
            lane.Record(new FileInfo(other!), complete);
            Expect(!lane.CanContinue && !lane.HasWork, "no backlog may remain once both files were taken");
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
