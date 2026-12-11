using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Threading;

namespace Nota;

public partial class MainWindow : Window
{
    internal sealed record WorkflowTarget((NodeInstance Node, string Output) Binding, string Snapshot, bool UsesSelection);

    internal WorkflowTarget CaptureWorkflowTarget((NodeInstance Node, string Output)? binding = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if ((binding ?? AnalysisTable()) is not { } table || !_nodes.Contains(table.Node))
            throw new FormatException("Select an existing table to bind to $table.");
        return new WorkflowTarget(table, SerializeGraph(), binding is null);
    }

    internal void InsertReviewedWorkflow(WorkflowTarget target, string proposal, bool approved, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        token.ThrowIfCancellationRequested();
        if (!approved) throw new InvalidOperationException("Approve insertion before adding a generated workflow.");
        if (!IsWorkflowTargetCurrent(target))
            throw new InvalidOperationException("The selected source or graph has changed since the request was prepared.");
        token.ThrowIfCancellationRequested();
        InsertWorkflowProposal(proposal, target.Binding);
    }

    internal bool IsWorkflowTargetCurrent(WorkflowTarget target)
    {
        Dispatcher.UIThread.VerifyAccess();
        return _nodes.Contains(target.Binding.Node) && target.Snapshot == SerializeGraph() &&
            (!target.UsesSelection || AnalysisTable() == target.Binding);
    }

    // Both the optional binding and the actual source path stay local to the editor.
    internal void InsertWorkflowProposal(string json, (NodeInstance Node, string Output)? binding = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_restoring) throw new InvalidOperationException("Finish restoring the graph before inserting a workflow.");
        if ((binding ?? AnalysisTable()) is not { } table || !_nodes.Contains(table.Node))
            throw new FormatException("Select an existing table to bind to $table.");
        Port output = table.Node.Type.Outputs.FirstOrDefault(p => p.Name == table.Output && p.Type == "frame")
            ?? throw new FormatException("The bound node has no frame output with that name.");
        WorkflowProposal.Plan plan = WorkflowProposal.Validate(json, _allTypes, output);
        Shape sourceDot = FindDot(table.Node, table.Output, isInput: false)
            ?? throw new InvalidOperationException("The bound table's output is unavailable on the canvas.");

        // All edges target new nodes, so insertion can only append to model state. Roll back just
        // that work on failure, keeping existing visuals, selection, results and history intact.
        string before = SerializeGraph();
        int nodeCount = _nodes.Count, edgeCount = _edges.Count, wireCount = _wires.Count;
        var existingChildren = NodeCanvas.Children.ToHashSet();
        var usedIds = _nodes.Select(n => n.Id).ToHashSet();
        var added = new Dictionary<string, NodeInstance>();
        int nextId = _nextId;
        try
        {
            WithoutChipRefresh(() =>
            {
                NodeCanvas.UpdateLayout();
                double top = NodeCanvas.Children.OfType<Border>().Where(b => b.Tag is NodeInstance or GroupBox or TextNote)
                    .Select(b => Canvas.GetTop(b) + b.Bounds.Height).DefaultIfEmpty(0).Max() + 60;
                foreach (WorkflowProposal.Step step in plan.Steps)
                {
                    string id;
                    do { id = $"n{nextId++}•"; } while (!usedIds.Add(id));
                    added.Add(step.Id, AddNode(step.Type, table.Node.X, top, id, step.Params));
                }
                LayoutWorkflow(plan, added, table.Node.X, top);

                // Resolve every visual endpoint before adding the first wire. Manifest validation
                // has already checked the names, types and cardinalities.
                var dots = new List<(Shape From, Shape To)>();
                foreach (Edge edge in plan.Edges)
                {
                    Shape? from = edge.SourceId == WorkflowProposal.Table
                        ? sourceDot : FindDot(added[edge.SourceId], edge.SourceOut, isInput: false);
                    Shape? to = FindDot(added[edge.TargetId], edge.TargetIn, isInput: true);
                    if (from is null || to is null)
                        throw new InvalidOperationException($"Could not place the wire into '{edge.TargetId}.{edge.TargetIn}'.");
                    dots.Add((from, to));
                }
                foreach (var (from, to) in dots) AddWire(from, to);
            });
        }
        catch
        {
            foreach (Control child in NodeCanvas.Children.Where(c => !existingChildren.Contains(c)).ToList())
                NodeCanvas.Children.Remove(child);
            var inserted = _nodes.Skip(nodeCount).Select(n => n.Id).ToHashSet();
            foreach (var key in _chipViews.Keys.Where(k => inserted.Contains(k.Node)).ToList()) _chipViews.Remove(key);
            _nodes.RemoveRange(nodeCount, _nodes.Count - nodeCount);
            _edges.RemoveRange(edgeCount, _edges.Count - edgeCount);
            _wires.RemoveRange(wireCount, _wires.Count - wireCount);
            UpdateEmptyHint();
            throw;
        }

        _nextId = nextId;
        PushUndo(before);   // commit the captured snapshot only after the whole insertion succeeds
        SetStatus($"inserted workflow · {added.Count} nodes · press Run", StatusKind.Success);
    }

    private void LayoutWorkflow(WorkflowProposal.Plan plan, Dictionary<string, NodeInstance> added, double left, double top)
    {
        NodeCanvas.UpdateLayout();
        foreach (var column in plan.Steps.GroupBy(s => s.Depth).OrderBy(g => g.Key))
        {
            double y = top, width = 0;
            foreach (WorkflowProposal.Step step in column)
            {
                NodeInstance node = added[step.Id];
                Border box = NodeBox(node)!;
                node.X = left;
                node.Y = y;
                Canvas.SetLeft(box, left);
                Canvas.SetTop(box, y);
                y += box.Bounds.Height + 30;
                width = Math.Max(width, box.Bounds.Width);
            }
            left += width + 40;
        }
        NodeCanvas.UpdateLayout();   // the shared wire renderer reads the final port positions
    }
}
