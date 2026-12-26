using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine.Tests;

public class TaskRunLifecycleTests
{
    private static readonly TaskRunState[] FinalStates =
        [Succeeded, Skipped, Failed, Cancelled, CannotExecute, TimedOut, OutOfMemory, WorkerLost, Fatal];

    [Fact]
    public void Only_the_expected_states_are_final() =>
        Assert.Equal(FinalStates.Order(), Enum.GetValues<TaskRunState>().Where(TaskRunLifecycle.IsFinal).Order());

    [Fact]
    public void Final_states_allow_no_moves() =>
        Assert.All(FinalStates, from =>
            Assert.DoesNotContain(Enum.GetValues<TaskRunState>(), to => TaskRunLifecycle.CanTransition(from, to)));

    [Fact]
    public void Every_unfinished_state_can_be_cancelled() =>
        Assert.All(
            Enum.GetValues<TaskRunState>().Except(FinalStates),
            from => Assert.True(TaskRunLifecycle.CanTransition(from, Cancelled)));

    [Fact]
    public void Every_state_can_be_reached()
    {
        var reached = new HashSet<TaskRunState> { Created };
        var pending = new Queue<TaskRunState>(reached);
        while (pending.TryDequeue(out var from))
        {
            foreach (var to in Enum.GetValues<TaskRunState>())
            {
                if (TaskRunLifecycle.CanTransition(from, to) && reached.Add(to))
                {
                    pending.Enqueue(to);
                }
            }
        }

        Assert.Equal(Enum.GetValues<TaskRunState>(), reached.Order());
    }

    [Theory]
    [InlineData(Created, Running)]
    [InlineData(Queued, Running)]
    [InlineData(Queued, Succeeded)]
    [InlineData(Assigned, Succeeded)]
    [InlineData(Running, Queued)]
    [InlineData(Running, Running)]
    public void Shortcuts_are_not_allowed(TaskRunState from, TaskRunState to) =>
        Assert.False(TaskRunLifecycle.CanTransition(from, to));
}
