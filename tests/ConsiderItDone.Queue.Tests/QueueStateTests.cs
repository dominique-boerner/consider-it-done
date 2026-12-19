using ConsiderItDone.Core;
using CsCheck;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// The states of the tasks of the queue, checked as a property: whatever several developers do, in
/// whatever order, with restarts between, every task changes only as a model of the rules says, and
/// the queue answers each step as the model does. CsCheck makes the sequences and, where one fails,
/// shrinks it to the shortest that still does, which the failure shows.
/// </summary>
public sealed class QueueStateTests
{
    private enum Act { Take, Release, ReleaseByHand, Done, DoneByHand, Remove, RemoveForced, Restart }

    private sealed record Step(Act Act, int Task, int Developer)
    {
        public override string ToString() => $"{Act}(task {Task}, {Developers[Developer]})";
    }

    private static readonly string[] Developers = ["alex", "kim", "sam"];
    private const int Tasks = 3;

    private static readonly Gen<Step[]> Sequences =
        Gen.Select(Gen.Enum<Act>(), Gen.Int[0, Tasks - 1], Gen.Int[0, Developers.Length - 1], (act, task, developer) => new Step(act, task, developer))
            .Array[1, 30];

    /// <summary>What the rules say of a task: its status and who has it, or that it is gone.</summary>
    private sealed record Model(QueueTaskStatus Status, string? Owner, bool Gone);

    [Fact]
    public void Whatever_several_developers_do_in_whatever_order_a_task_changes_only_as_the_rules_say()
    {
        Sequences.Sample(Play, iter: 200, print: steps => string.Join(", ", steps.Select(step => step.ToString())));
    }

    private static void Play(Step[] steps)
    {
        var folder = Path.Combine(Path.GetTempPath(), "cid-tests", "queue-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new QueueStore(folder);
            var ids = Enumerable.Range(0, Tasks).Select(i => store.Add("https://example.invalid/shop.git", $"Task {i}", "", $"SHOP-{i}", null).Task.Id).ToArray();
            var model = Enumerable.Repeat(new Model(QueueTaskStatus.Open, null, false), Tasks).ToArray();

            foreach (var step in steps)
            {
                var id = ids[step.Task];
                var by = Developers[step.Developer];
                var before = model[step.Task];
                if (step.Act == Act.Restart)
                {
                    store = new QueueStore(folder);
                }
                else
                {
                    var (answer, accepted, after) = step.Act switch
                    {
                        // Only an open task is taken, by one developer.
                        Act.Take => (store.Take(id, by, null), before.Status == QueueTaskStatus.Open, before with { Status = QueueTaskStatus.Taken, Owner = by }),

                        // A run gives back only what it has; by hand, anything is opened again.
                        Act.Release => (store.Release(id, by), before is { Status: QueueTaskStatus.Taken } && before.Owner == by, before with { Status = QueueTaskStatus.Open, Owner = null }),
                        Act.ReleaseByHand => (store.Release(id, null), true, before with { Status = QueueTaskStatus.Open, Owner = null }),

                        // A run marks done only what it has, or had and is done already; by hand, anything.
                        Act.Done => (store.Done(id, by, null, null), before.Status != QueueTaskStatus.Open && before.Owner == by, before with { Status = QueueTaskStatus.Done }),
                        Act.DoneByHand => (store.Done(id, null, null, null), true, before with { Status = QueueTaskStatus.Done }),

                        // What a run works on goes only on purpose.
                        Act.Remove => (store.Remove(id, false), before.Status != QueueTaskStatus.Taken, before with { Gone = true }),
                        _ => (store.Remove(id, true), true, before with { Gone = true }),
                    };

                    if (before.Gone)
                    {
                        Assert.Null(answer);
                    }
                    else
                    {
                        Assert.NotNull(answer);
                        Assert.Equal(accepted, answer.Accepted);
                        if (accepted) model[step.Task] = after;
                    }
                }

                // Every task stands as the model says, read from the file anew.
                for (var i = 0; i < Tasks; i++)
                {
                    var task = store.Get(ids[i]);
                    if (model[i].Gone)
                    {
                        Assert.Null(task);
                        continue;
                    }

                    Assert.NotNull(task);
                    Assert.Equal((model[i].Status, model[i].Owner), (task.Status, task.TakenBy));

                    // A task that is taken has its one owner; an open one has none.
                    if (task.Status == QueueTaskStatus.Taken) Assert.NotNull(task.TakenBy);
                    if (task.Status == QueueTaskStatus.Open) Assert.Null(task.TakenBy);
                }

                Assert.Equal(model.Count(task => !task.Gone), store.List().Count);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
