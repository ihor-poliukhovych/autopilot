using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private sealed partial class RunContext
    {
        private Task AheadWaitAsync(string id) => aheadInflight.TryGetValue(id, out var ahead) ? ahead : Task.CompletedTask;

        // Triages the queued tasks that have no valid stored triage, in queue order, up to pool.triage.concurrency
        // at a time. Each triage counts against the budget. Ends when the run ends, is cancelled or stops.
        async Task TriageAheadAsync(CancellationToken token)
        {
            var tasks = _options.Tasks!;
            var attempted = new HashSet<string>(StringComparer.Ordinal);
            var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var active = new List<Task>();

            // A task whose depends-on task is still in the pool is not triaged ahead: the code it builds on is not there
            // yet, so triage could only ask a person to wait. It is triaged once its dependencies have left the pool.
            async Task<bool> WaitsForDependencyAsync(string id)
            {
                if (!dependencies.TryGetValue(id, out var ids))
                {
                    try
                    {
                        ids = (await tasks.DescribeAsync(id, token).ConfigureAwait(false))?.DependsOn ?? [];
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ids = [];
                    }

                    dependencies[id] = ids;
                }

                if (ids.Count == 0)
                {
                    return false;
                }

                var queued = pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
                return ids.Any(queued.Contains);
            }

            try
            {
                while (!token.IsCancellationRequested && stopped is null)
                {
                    active.RemoveAll(t => t.IsCompleted);
                    var width = Math.Max(1, _options.Config().Triage.Concurrency);
                    var queued = Volatile.Read(ref queuedNow);
                    var started = false;
                    if (active.Count < width)
                    {
                        foreach (var id in queued)
                        {
                            if (attempted.Contains(id) || await WaitsForDependencyAsync(id).ConfigureAwait(false))
                            {
                                continue;
                            }

                            attempted.Add(id);

                            // A task the integration branch already holds gets no agent, also not an early triage.
                            if (await tasks.IntegratedAsync(id, token).ConfigureAwait(false) is not null
                                || (await tasks.TriageStateAsync(id, token).ConfigureAwait(false)).State != PoolTriageState.Missing
                                || _options.TaskLock?.TriageHolder(projectKey, id) is not null)
                            {
                                continue;
                            }

                            // Announce first, then look whether the task's own run has begun: either that run sees
                            // this triage and waits for it, or this step sees the run and leaves the task alone.
                            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            aheadInflight[id] = done.Task;
                            if (startedIds.ContainsKey(id) || Reserve(id, "triage") is not null)
                            {
                                var budgetOut = !startedIds.ContainsKey(id);
                                aheadInflight.TryRemove(id, out _);
                                done.SetResult();
                                if (budgetOut)
                                {
                                    return;
                                }

                                continue;
                            }

                            var triage = TriageOneAsync(id, done, token);
                            active.Add(triage);
                            started = true;
                            break;
                        }
                    }

                    if (!started)
                    {
                        _options.TriageAheadIdle?.Invoke(queued, active.Count(t => !t.IsCompleted));
                        await Task.Delay(Min(_options.PollInterval, TimeSpan.FromMilliseconds(200)), token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The pool is stopping; the look-ahead ends with it.
            }
            catch (Exception)
            {
                // A failing look-ahead never stops the pool: a task is triaged by its own run when it is not yet.
            }
            finally
            {
                try { await Task.WhenAll(active).ConfigureAwait(false); } catch (Exception) { /* each triage reports its own failure; this only waits for them to end */ }
            }
        }

        async Task TriageOneAsync(string id, TaskCompletionSource done, CancellationToken token)
        {
            try
            {
                var triage = await _options.Tasks!.RetriageAsync(id, token).ConfigureAwait(false);
                // "Already done" is not a question to answer: the task's own run parks it, and the re-check verifies it.
                if (triage.State == PoolTriageState.NeedsHuman && !triage.AlreadyDone)
                {
                    var queuedBefore = pool.List().Any(e => e.WorkItemId == id);
                    var answerBegan = clock.GetUtcNow();
                    await AnswerAheadAsync(id, triage, token).ConfigureAwait(false);
                    await KeepAnsweredTaskQueuedAsync(id, queuedBefore, answerBegan, token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The task's own run triages it again and reports what is wrong.
            }
            finally
            {
                aheadInflight.TryRemove(id, out _);
                done.TrySetResult();
            }
        }

        // A task the master answered ahead and whose stored triage is agent-ready is never lost from the queue while the run is
        // alive: when it left the pool meanwhile without being started, parked or closed, it is queued again and says so.
        async Task KeepAnsweredTaskQueuedAsync(string id, bool queuedBefore, DateTimeOffset answerBegan, CancellationToken token)
        {
            if (!queuedBefore || startedIds.ContainsKey(id) || stopped is not null || pool.List().Any(e => e.WorkItemId == id)
                || (state?.Parked().Any(p => p.WorkItemId == id) ?? false))
            {
                return;
            }

            // A person's removal (pool remove, the Pool page) after the answer began holds; pool add clears the record.
            if (state?.PersonRemovedAt(id) is { } removedAt && removedAt >= answerBegan)
            {
                return;
            }

            var tasks = _options.Tasks!;
            if (await tasks.IsGoneAsync(id, token).ConfigureAwait(false) || await tasks.IsPersonAsync(id, token).ConfigureAwait(false)
                || (await tasks.TriageStateAsync(id, token).ConfigureAwait(false)).State != PoolTriageState.AgentReady)
            {
                return;
            }

            pool.Add(id);
            Record(PoolRunEvent.Retriage, id, "The pool master's answer left the task out of the queue; it was queued again and goes on in this run.");
        }

        // Autopilot mode: the master answers a question background triage just asked, one at a time, within the
        // run's budget and decision cap and the same stayHuman and always-ask rules, and the task is triaged again.
        // A question it must not answer stays in the Inbox; a used-up budget or a master that is down ends the ahead
        // answers without pausing the pool (the task's own run deals with it then).
        async Task AnswerAheadAsync(string id, PoolTriage triage, CancellationToken token)
        {
            var config = _options.Config();
            if (!unattended || !config.Master.Enabled || _options.Master is not { } master || Volatile.Read(ref aheadAnswersOff)
                || PoolSettingsResolver.Resolve(config, state?.Override(), state?.AutopilotMode()).AnswerHumanQuestions?.Value != true)
            {
                return;
            }

            await aheadAnswerGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref aheadAnswersOff) || stopped is not null)
                {
                    return;
                }

                var tasks = _options.Tasks!;
                var info = await tasks.DescribeAsync(id, token).ConfigureAwait(false);
                string? NoPause(string? task, string kind) => Reserve(task, kind, pause: false);
                var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(triage.Detail, triage.Options, triage.Recommended);
                var verdict = await _runner.AnswerAsync(id, info, triage.Detail, parsed.Options, parsed.Recommended is { } zero ? zero + 1 : null, master, config, NoPause, decisions,
                    decisionLimit, tasks, token).ConfigureAwait(false);
                // The decision limit holds every further answer until the window frees a place: the task's own
                // run answers it then.
                if (verdict.Stop is not null || verdict.Down is not null || verdict.Held is not null)
                {
                    Volatile.Write(ref aheadAnswersOff, true);
                    return;
                }

                if (verdict.Park is not null)
                {
                    // Left to a person (stayHuman, the safety net): the question stays in the Inbox.
                    return;
                }

                if (Reserve(id, "triage", pause: false) is not null)
                {
                    Volatile.Write(ref aheadAnswersOff, true);
                    return;
                }

                await tasks.RetriageAsync(id, token).ConfigureAwait(false);
            }
            finally
            {
                aheadAnswerGate.Release();
            }
        }
    }
}
