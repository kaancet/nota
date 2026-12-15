using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Nota;

public partial class MainWindow : Window
{
    // --- group library (_misc/MASTER-PLAN.md M8b, protocol 2.1) ---
    // The library (~/.nota/nodes) is copy-only: a group used in a file is always a copy in the file's `groups`.
    // The manifest gives each library group's definition (`library`); file versions never replace it here.

    private readonly Dictionary<string, JsonElement> _library = new();   // kind -> library definition
    private readonly Dictionary<string, NodeType> _libTypes = new();     // kind -> its palette entry, restored when a file drops its own copy
    private int _embedded;   // library groups copied into the file by the last load (OpenGraphFile: file counts as modified)

    // manifest load: remember the library groups
    private void ReadLibrary(JsonElement node, NodeType t)
    {
        if (Opt(node, "library") is not JsonElement lib) return;
        _library[t.Kind] = lib.Clone();
        _libTypes[t.Kind] = t;
    }

    // placing a library group (palette, or a file that has no copy of it): copy its definition into the file
    private void EmbedFromLibrary(string kind)
    {
        if (Scope is not null || !kind.StartsWith("composite.") || _groups.ContainsKey(kind) || !_library.TryGetValue(kind, out JsonElement lib)) return;
        _groups[kind] = lib;
        _embedded++;
    }

    private bool LibraryDiffers(string kind) =>
        _library.TryGetValue(kind, out JsonElement lib) && _groups.TryGetValue(kind, out JsonElement mine)
        && !JsonNode.DeepEquals(JsonNode.Parse(lib.GetRawText()), JsonNode.Parse(mine.GetRawText()));

    // the Info panel's group buttons (a selected group node)
    private Control GroupLibraryButtons(NodeInstance inst)
    {
        string kind = inst.Type.Kind;
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Button B(string text, string tip, Action click)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 6) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => click();
            row.Children.Add(b);
            return b;
        }
        B("Save to library", "store this group in ~/.nota/nodes, to insert it in other files from the palette",
          () => _ = SaveToLibrary(inst));
        if (LibraryDiffers(kind))
            B("Update from library", "replace this file's copy with the library's version (every node of this group)",
              () => UpdateFromLibrary(kind));
        B("Make unique", "give this node its own copy, so editing it leaves the other nodes of this group alone",
          () => MakeUnique(inst));
        return row;
    }

    // Save to library (L1/L2): the kind becomes composite.<name> unless it already is a library kind; a different
    // library copy of that kind asks Overwrite / Save as new copy / Cancel. The file's group nodes follow the kind.
    private async Task SaveToLibrary(NodeInstance inst)
    {
        string kind = inst.Type.Kind;
        if (!_groups.ContainsKey(kind)) return;
        JsonObject def = GroupDef(kind);
        string name = def["name"]?.GetValue<string>() ?? "Group";
        string target = _library.ContainsKey(kind) ? kind : $"composite.{Slug(name)}";
        if (target != kind && _groups.ContainsKey(target)) target = UniqueKind(target);   // another group of this file has it
        def["kind"] = target;

        JsonElement? r = BackendRequest("save_group", new { definition = def });
        if (r is null) return;
        if (r.Value.TryGetProperty("error", out JsonElement err))
        {
            string msg = err.GetProperty("message").GetString() ?? "";
            if (!msg.Contains("already has a different")) { SetStatus($"save to library: {msg}", StatusKind.Error); return; }
            string? choice = await AskLibraryClash(name);
            if (choice is null) return;
            if (choice == "copy")
            {
                string baseKind = target;
                target = UniqueKind(baseKind);
                def["kind"] = target;
                def["name"] = $"{name} {target[(baseKind.Length + 1)..]}";
            }
            r = BackendRequest("save_group", new { definition = def, overwrite = choice == "overwrite" });
            if (r is null) return;
            if (r.Value.TryGetProperty("error", out err))
            {
                SetStatus($"save to library: {err.GetProperty("message").GetString()}", StatusKind.Error);
                return;
            }
        }
        JsonElement res = r.Value.GetProperty("result");
        NodeType t = ParseNodeType(res);
        ReadLibrary(res, t);
        _allTypes.RemoveAll(x => x.Kind == target);
        _allTypes.Add(t);
        if (target != kind) SwitchKind(n => n.kind == kind, kind, target, JsonSerializer.SerializeToElement(def));
        else SyncPanels();   // the Update button may go away
        RebuildPalette(SearchBox.Text ?? "");
        SetStatus($"saved {def["name"]} to the library ({target})", StatusKind.Success);
    }

    private Task<string?> AskLibraryClash(string name)
    {
        var overwrite = new Button { Content = "Overwrite" };
        var copy = new Button { Content = "Save as new copy", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dlg = new Window
        {
            Title = "Already in the library", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"The library already has a different group called \"{name}\". Overwrite it, or save this one as a new copy?",
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 360,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancel, overwrite, copy },
                    },
                },
            },
        };
        overwrite.Click += (_, _) => dlg.Close("overwrite");
        copy.Click += (_, _) => dlg.Close("copy");
        cancel.Click += (_, _) => dlg.Close();
        return dlg.ShowDialog<string?>(this);   // closing the window = null = cancel
    }

    // every node of this group takes the library's version (one undo step); wires on removed ports go, with a warning
    private void UpdateFromLibrary(string kind)
    {
        Snapshot();
        SavedGraph g = BuildSavedGraph();
        var groups = new Dictionary<string, JsonElement>(g.groups ?? new()) { [kind] = _library[kind] };
        int lost = LostWires(g, kind, JsonNode.Parse(_library[kind].GetRawText())!.AsObject());
        Replace(g with { groups = groups });
        if (lost > 0) SetStatus($"updated from the library · {lost} wire(s) removed (inputs/outputs gone)", StatusKind.Warning);
        else SetStatus("updated from the library", StatusKind.Success);
    }

    // this node gets its own copy of the group (composite.<kind>_2, "<name> 2"); the other nodes keep the original
    private void MakeUnique(NodeInstance inst)
    {
        string kind = inst.Type.Kind;
        if (!_groups.ContainsKey(kind)) return;
        string target = UniqueKind(kind);
        JsonObject def = GroupDef(kind);
        def["kind"] = target;
        def["name"] = $"{def["name"]?.GetValue<string>() ?? "Group"} {target[(kind.Length + 1)..]}";
        SwitchKind(n => n.id == inst.Id, kind, target, JsonSerializer.SerializeToElement(def));
        SetStatus($"made unique: {def["name"]}", StatusKind.Success);
    }

    // nodes matching `which` change from kind `from` to `to` (definition `def`), one undo step; `from` stays in the
    // file only if a node still uses it
    private void SwitchKind(Func<SavedNode, bool> which, string from, string to, JsonElement def)
    {
        Snapshot();
        SavedGraph g = BuildSavedGraph();
        List<SavedNode> nodes = g.nodes.Select(n => which(n) ? n with { kind = to } : n).ToList();
        var groups = new Dictionary<string, JsonElement>(g.groups ?? new()) { [to] = def };
        if (!nodes.Any(n => n.kind == from)) groups.Remove(from);
        Replace(g with { nodes = nodes, groups = groups });
    }

    // load `g` as an edit of the current graph (undo already pushed); the selection follows the node ids
    private void Replace(SavedGraph g)
    {
        var sel = _selNodes.Select(b => b.Tag).OfType<NodeInstance>().Select(n => n.Id).ToHashSet();
        _restoring = true;
        try { LoadGraph(JsonSerializer.Serialize(g)); } finally { _restoring = false; }
        foreach (NodeInstance n in _nodes.Where(n => sel.Contains(n.Id)).ToList())
            if (NodeBox(n) is Border b) SelectNode(b, additive: true);
    }

    // a group kind used by neither this file, the library nor the palette (base, base_2, base_3, …)
    private string UniqueKind(string want) =>
        UniqueKey(_groups.Keys.Concat(_library.Keys).Concat(_allTypes.Select(t => t.Kind)), want);
}
