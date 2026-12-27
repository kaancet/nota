using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nota;

// The desktop builder and the experimental batch use the same local ledger.
// Persist the worst-case estimate before sending, so a stopped process cannot free it.
internal sealed class OpenAIWorkflowBudget : IDisposable
{
    internal const int AttemptLimit = 12;
    internal const decimal CostLimit = 1m;
    private readonly FileStream _lock;
    private readonly string _path;
    private readonly List<Attempt> _attempts;

    internal sealed record Attempt(string Case, string PayloadSha256, decimal ReservedUsd, decimal AccountedUsd,
                                   bool Settled, bool OutsideBound);

    internal OpenAIWorkflowBudget(string directory)
    {
        Directory.CreateDirectory(directory);
        _lock = new FileStream(Path.Combine(directory, "attempts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _path = Path.Combine(directory, "attempts.json");
            _attempts = File.Exists(_path)
                ? JsonSerializer.Deserialize<List<Attempt>>(File.ReadAllText(_path), WorkflowJson.Options)
                    ?? throw new InvalidDataException("The phase attempt ledger is empty or damaged.")
                : new List<Attempt>();
            if (_attempts.Count > AttemptLimit || _attempts.Any(a => a is null || string.IsNullOrEmpty(a.Case) ||
                a.PayloadSha256?.Length != 64 || a.ReservedUsd <= 0 || a.AccountedUsd < 0 ||
                (!a.Settled && a.ReservedUsd != a.AccountedUsd)) ||
                _attempts.Select(a => a.Case).Distinct(StringComparer.Ordinal).Count() != _attempts.Count)
                throw new InvalidDataException("The phase attempt ledger is damaged.");
        }
        catch { _lock.Dispose(); throw; }
    }

    internal int Count => _attempts.Count;
    internal decimal AccountedUsd => _attempts.Sum(a => a.AccountedUsd);
    internal int RemainingAttempts => AttemptLimit - Count;
    internal decimal RemainingUsd => Math.Max(0, CostLimit - AccountedUsd);
    internal bool AlreadyAttempted(string caseId) => _attempts.Any(a => a.Case == caseId);

    internal void CheckBatch(int attempts, decimal maximum)
    {
        if (attempts < 0 || attempts > AttemptLimit - Count) throw new InvalidOperationException("The phase request-attempt limit would be exceeded.");
        if (maximum < 0 || maximum > CostLimit - AccountedUsd || _attempts.Any(a => a.OutsideBound))
            throw new InvalidOperationException("The phase expenditure bound prevents another request.");
    }

    internal void Reserve(string caseId, OpenAIWorkflowPayload request)
    {
        if (AlreadyAttempted(caseId)) throw new InvalidOperationException("This reviewed case has already used its attempt.");
        CheckBatch(1, request.MaximumEstimatedCost);
        _attempts.Add(new Attempt(caseId, request.Sha256, request.MaximumEstimatedCost, request.MaximumEstimatedCost, false, false));
        Save();
    }

    internal decimal Finish(string caseId, OpenAIWorkflowPayload request, OpenAIWorkflowUsage? usage)
    {
        int index = _attempts.FindIndex(a => a.Case == caseId && a.PayloadSha256 == request.Sha256 && !a.Settled);
        if (index < 0) throw new InvalidOperationException("The attempted request did not match a pending reservation.");
        Attempt attempt = _attempts[index];
        decimal accounted = usage is null ? attempt.ReservedUsd
            : request.Model.Estimate(usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens ?? 0);
        bool outsideBound = usage is not null &&
            (usage.InputTokens > request.InputTokenBound || usage.OutputTokens > OpenAIWorkflowModel.MaxOutputTokens);
        _attempts[index] = attempt with { AccountedUsd = accounted, Settled = true, OutsideBound = outsideBound };
        Save();
        return accounted;
    }

    private void Save()
    {
        string temporary = _path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, _attempts, WorkflowJson.Options);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _path, overwrite: true);
    }

    public void Dispose() => _lock.Dispose();
}
