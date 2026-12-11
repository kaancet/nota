using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nota;

internal enum WorkflowColumnType { Boolean, Integer, Number, Text, Date, DateTime }
internal enum WorkflowColumnRole { Unspecified, Identifier, Group, Measurement, Time }

// These types contain only declared structure. The local name never enters the request model.
internal sealed record LocalWorkflowColumn(string Name, WorkflowColumnType Type, WorkflowColumnRole Role = WorkflowColumnRole.Unspecified);
internal sealed record WorkflowColumn(string Id, string Type, string Role);

internal sealed class WorkflowColumnAliases
{
    internal const string Prefix = "column_";
    private readonly Dictionary<string, string> _localNames = new(StringComparer.Ordinal);
    internal IReadOnlyList<WorkflowColumn> Columns { get; }

    internal WorkflowColumnAliases(IReadOnlyList<LocalWorkflowColumn> structure)
    {
        if (structure.Count > 128) throw new FormatException("Workflow context supports up to 128 declared columns.");
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LocalWorkflowColumn column in structure)
        {
            if (column?.Name is not string name || !WorkflowProposal.IsColumnName(name))
                throw new FormatException("A declared column name is outside the workflow column grammar.");
            if (!occupied.Add(name)) throw new FormatException("The declared column names are ambiguous.");
            if (!Enum.IsDefined(column.Type) || !Enum.IsDefined(column.Role))
                throw new FormatException("Choose a supported structural column type and role.");
        }

        var columns = new List<WorkflowColumn>();
        int nextId = 1;
        foreach (LocalWorkflowColumn column in structure)
        {
            string alias;
            do { alias = Prefix + (nextId++).ToString("D3", CultureInfo.InvariantCulture); } while (occupied.Contains(alias));
            _localNames.Add(alias, column.Name);
            columns.Add(new WorkflowColumn(alias, column.Type.ToString().ToLowerInvariant(), column.Role.ToString().ToLowerInvariant()));
        }
        Columns = columns.AsReadOnly();
    }

    internal void CheckReviewedText(string text)
        => CheckReviewedText(text, _localNames.Values);

    internal static void CheckReviewedText(string text, IEnumerable<string> localNames)
    {
        // This is a conservative guard for known names, not an identifier for arbitrary research data.
        if (localNames.Any(name => name.Length > 0 && Regex.IsMatch(text, @"(?<![A-Za-z0-9_])" + Regex.Escape(name) + @"(?![A-Za-z0-9_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new FormatException("Use artificial column identifiers in the reviewed instructions.");
    }

    // Only marked references in the local draft are rewritten. The user then edits and reviews
    // the external text independently; this substitution cannot recognize sensitive prose.
    internal string ExpandDraft(string draft) => Regex.Replace(draft, @"\[\[([^\[\]\r\n]+)\]\]", match =>
        _localNames.FirstOrDefault(entry => entry.Value == match.Groups[1].Value).Key
            ?? throw new FormatException("A marked column reference is not in the local schema."));

    internal string ResolveProposal(string proposalJson) => WorkflowProposal.ResolveColumns(proposalJson, alias =>
        _localNames.TryGetValue(alias, out string? name) ? name : throw new FormatException("The workflow refers to an unknown column alias."));
}
