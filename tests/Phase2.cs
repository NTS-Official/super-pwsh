using System.Management.Automation;
using System.Text.Json;
using static SuperPwsh.Tests.Phase1A;

namespace SuperPwsh.Tests;

public static class Phase2
{
    private static EditorOptions Options(string json)
    {
        var session = new EditorSession(); session.Configure(json); return session.Options;
    }
    public static string[] Replay()
    {
        string path = Path.GetTempFileName();
        try
        {
            var h = new HistoryStore(path); h.Add("go old"); h.Add("go recent");
            var passed = new List<string>();
            void Run(string name, Action test) { test(); passed.Add(name); }
            static string Bar(EditorOptions options, LineEditor editor) =>
                TextWidth.WithoutSgr(string.Join('\n', ShortcutBar.Build(options, editor, 100, 2)));
            Run("Spec and native adapter results retain their C# deconstruction order", () =>
            {
                using var session = new EditorSession();
                var (name, source, enabled) = session.GetSpecs().Single(spec => spec.Name == "git");
                Check((name, source, enabled) == ("git", "BuiltIn", true), "Spec fields changed order");
                var adapter = new NativeAdapterInfo("tool", "kind", "generator", "loaded", "path", "source", 3, true);
                var (tool, kind, generator, state, pathName, origin, count, active) = adapter;
                Check((tool, kind, generator, state, pathName, origin, count, active) ==
                    ("tool", "kind", "generator", "loaded", "path", "source", 3, true), "Adapter fields changed order");
            });
            Run("Panels switch at 57 cells and preserve the menu, divider and tip widths", () =>
            {
                var renderer = new TerminalRenderer(Options("{}"), h);
                Check(renderer.PanelWidths(56) == (56, 56), "Narrow panels should stack");
                Check(renderer.PanelWidths(57) == (32, 24), "Minimum paired panel widths");
                Check(renderer.PanelWidths(101) == (60, 40), "Menu and tips should split the usable width 60/40");
                for (int width = 58; width <= 200; width++)
                {
                    var (menu, tips) = renderer.PanelWidths(width);
                    Check(menu >= 32 && tips >= 24 && menu + 1 + tips == width, $"Invalid panel widths at {width}");
                }
                foreach (var (percent, expected) in new[] { (1, 32), (65, 65), (99, 76) })
                {
                    var custom = new TerminalRenderer(Options($"{{\"MenuWidthPercent\":{percent}}}"), h);
                    Check(custom.PanelWidths(101) == (expected, 100 - expected) && custom.PanelWidths(56) == (56, 56),
                        $"Incorrect panel ratio at {percent}%");
                }
            });
            Run("Page keys follow the visible candidate rows after a resize", () =>
            {
                var options = Options("""{"MaxColumns":1,"MaxRows":6,"HeightPercent":25,"LiveInsertOnNavigate":false}""");
                var editor = new LineEditor(h, options:options);
                Type(editor, "go");
                editor.Apply(Pending(editor, Enumerable.Range(1, 20).Select(i => $"go{i}").ToArray()));
                var renderer = new TerminalRenderer(options, h);
                Press(editor, Down);
                foreach (var (height, rows) in new[] { (20, 5), (12, 3), (60, 6), (5, 1) })
                {
                    var (visible, lines, keys) = renderer.BuildPanels(editor, 101, height, 1);
                    Check(editor.Menu.VisibleRows == rows && visible == 1 && lines.Count + keys.Length < height,
                        $"Incorrect menu height at {height}");
                    Press(editor, 34);
                    Check(editor.Menu.SelectedIndex == rows, $"PageDown at {height}");
                    Press(editor, 33);
                    Check(editor.Menu.SelectedIndex == 0, $"PageUp at {height}");
                }
                Check(Options("""{"HeightPercent":1}""").PanelRows(10) == 1 &&
                      Options("""{"HeightPercent":100}""").PanelRows(10) == 8 &&
                      Options("{}").PanelRows(12) == 4, "Extreme or default height limit");
            });
            Run("F1 expands and collapses configured tip rows within the window", () =>
            {
                var options = Options("""{"TipRows":2,"ExpandedTipRows":5,"ShowHints":false}""");
                var editor = new LineEditor(h, options:options);
                var renderer = new TerminalRenderer(options, h);
                foreach (int expected in new[] { 2, 5, 2 })
                {
                    var tips = new DisplayHints([], [], "one\ntwo\nthree\nfour\nfive\nsix", "", editor.Expanded, "", []);
                    renderer.Hints = Microsoft.FSharp.Core.FSharpOption<DisplayHints>.Some(tips);
                    foreach (int width in new[] { 40, 57, 101 })
                    {
                        var (_, lines, _) = renderer.BuildPanels(editor, width, 12, 1);
                        Check(lines.Count == expected, $"Wrong tip limit at width {width}");
                        var (visible, clipped, _) = renderer.BuildPanels(editor, width, 3, 1);
                        Check(visible == 1 && clipped.Count <= 2, "Tips hid the input");
                    }
                    Press(editor, 112);
                }
            });
            Run("Tips share menu rows, stack before shortcuts and leave the active edit alone", () =>
            {
                var options = Options("""{"Language":"zh-CN","MaxColumns":1,"LiveInsertOnNavigate":false}""");
                var editor = new LineEditor(h, options:options);
                Type(editor, "go");
                var snapshot = Pending(editor, "gone", "going");
                editor.Apply(snapshot);
                var renderer = new TerminalRenderer(options, h);
                var tips = new DisplayHints([], [new(0, 1, "其他", 1), new(1, 1, "当前", 2)],
                    "说明", "go(name)", false, "", []);
                renderer.Hints = Microsoft.FSharp.Core.FSharpOption<DisplayHints>.Some(tips);
                var original = editor.Document;
                foreach (int width in new[] { 56, 57, 101 })
                {
                    var (visible, lines, shortcuts) = renderer.BuildPanels(editor, width, 12, 1);
                    string[] rows = lines.Select(TextWidth.WithoutSgr).ToArray();
                    Check(visible == 1 && shortcuts.Length == 2 && string.Concat(shortcuts).Contains("提示"),
                        $"Lost shortcut rows at {width}");
                    Check(rows.All(line => TextWidth.GetDisplayWidth(line) <= width), $"Wrapped a panel at {width}");
                    Check(rows[0].Contains("补全候选") && rows[1].Contains("gone") && rows[2].Contains("going"),
                        $"Menu rows changed at {width}");
                    int firstTip = width == 56 ? 3 : 0;
                    Check(rows.Length == firstTip + 3 && rows[firstTip].Contains("警告 · 当前") &&
                          rows[firstTip + 1].Contains("go(name)") && rows[firstTip + 2].Contains("说明"),
                        $"Wrong diagnostic, signature or hover order at {width}");
                    foreach (string row in rows)
                    {
                        var parts = row.Split('│');
                        Check(width == 56 ? parts.Length == 1 :
                            parts.Length == 2 && TextWidth.GetDisplayWidth(parts[0]) == (width == 57 ? 32 : 60),
                            $"Misplaced panel divider at {width}");
                    }
                }
                Press(editor, Down);
                for (int height = 1; height <= 12; height++)
                foreach (int width in new[] { 12, 31, 56, 57, 80 })
                {
                    var (visible, lines, keys) = renderer.BuildPanels(editor, width, height, 4);
                    Check(visible >= 1 && visible + lines.Count + keys.Length <= height, $"Panels overran {width}x{height}");
                }
                Check(editor.Document.Equals(original) && editor.Menu.SelectedIndex == 0 &&
                      snapshot.RangeOf(snapshot.Items[0]).Equals(new EditRange(0, 2)), "Panel layout changed the draft or edit");
                Press(editor, Enter);
                State(editor, "gone");
            });
            Run("Inline diagnostics can be hidden independently of underlines, help and selection", () =>
            {
                foreach (bool inline in new[] { true, false })
                {
                    var options = Options(inline ? "{}" : """{"InlineDiagnostics":false}""");
                    var editor = new LineEditor(h, options:options);
                    Type(editor, "abc");
                    Press(editor, Left, shift:true);
                    using var signal = new AutoResetEvent(false);
                    using var engine = new CompletionEngine();
                    var hints = new LineHints(editor, options, signal);
                    hints.Update(engine, null!, Environment.CurrentDirectory);
                    var document = editor.Document;
                    hints.PublishLocal(new Insights(document.Text, document.Cursor, document.Revision, [],
                        [new(1, 2, "problem", 2)], "details", "sig", null!, null!, [], [], null!, null!));
                    hints.Refresh();
                    var display = hints.Compose();
                    var colors = new SyntaxHighlighter(document.Text);
                    colors.SetHints(Microsoft.FSharp.Core.FSharpOption<DisplayHints>.Some(display));
                    Check(!colors.Underlined(0) && colors.Underlined(1) && colors.Underlined(2) &&
                        display.Diagnostics.Length == 1 && display.Signature == "sig" && display.Hover == "details",
                        "Inline diagnostic switch changed other displays");
                    Check(inline ? display.Decorations is [{ Offset: 3, Text: "problem", Kind: DecorationKind.Warning }] :
                        display.Decorations.Length == 0, "Unexpected diagnostic annotation");
                    Check(editor.Buffer.SelectedText == "c" && editor.Buffer.Text == "abc" && editor.Buffer.Cursor == 2,
                        "Decorations changed input or selection");
                    hints.Close();
                }
            });
            Run("Chinese shortcuts fit their display columns", () =>
            {
                var options = Options("""{"Language":"zh-CN"}""");
                var editor = new LineEditor(h, options:options);
                Check(Bar(options, editor).Contains("^R 历史"), "Shortcut bar ignored explicit language");
                for (int width = 9; width <= 120; width++)
                {
                    var lines = ShortcutBar.Build(options, editor, width, 2);
                    Check(lines.All(line => TextWidth.GetDisplayWidth(TextWidth.WithoutSgr(line)) < width),
                        $"Wide shortcut text wrapped at {width}");
                }
            });
            Run("Nano bar follows bindings and fits narrow screens", () =>
            {
                var options = Options("""{"KeyMap":{"Ctrl+R":"Ignore","Ctrl+G":"History","F2":"Ignore","Alt+A":"CodeActions"}}""");
                var editor = new LineEditor(h, options:options);
                string bar = Bar(options, editor);
                Check(bar.Contains("^G History") && !bar.Contains("^R") && bar.Contains("M-A Actions"), "stale key labels");
                for (int width = 1; width <= 120; width++)
                for (int rows = 0; rows <= 2; rows++)
                {
                    var lines = ShortcutBar.Build(options, editor, width, rows);
                    Check(lines.Length <= rows && lines.All(line => TextWidth.WithoutSgr(line).Length < width), "bar wrapped");
                    if (width >= 9 && rows > 0)
                        Check(lines.Any(line => line.Contains("\x1b[7m^\\") && line.Contains("Hints")), "missing toggle");
                }
            });
            Run("Win32 and VT hint toggle preserves preview, rename, draft and session preference", () =>
            {
                var options = new EditorOptions();
                var editor = new LineEditor(h, options:options);
                editor.HandleKey(Key(0xDC,'\\'), out _);
                State(editor, "\\");
                Check(options.ShowHints && Bar(options, editor).Contains("^R History"), "hints off by default");
                editor.Apply(Pending(editor, "one", "two"));
                Press(editor, Down);
                var original = editor.Document;
                Press(editor, 0xDC, ctrl:true);
                State(editor, "one", true);
                Check(editor.Document.Equals(original) && !options.ShowHints && options.ShowTooltips && Bar(options, editor) == "", "toggle changed preview");
                Press(editor, Esc);
                Press(editor, Enter);
                var next = new LineEditor(h, options:options);
                Check(Bar(options, next) == "", "next prompt forgot preference");
                var decoder = new VtInputDecoder(next);
                foreach (char ch in "\\\x1c") decoder.Feed(Key(0,ch),out _);
                State(next, "\\");
                Check(options.ShowHints, "VT FS ignored");
                Press(next, 114);
                Type(next, "newName");
                Check(Bar(options, next).Contains("Enter Preview"), "rename bar");
                foreach (char ch in "\x1b[92;5u") decoder.Feed(Key(0,ch),out _);
                Check(!options.ShowHints && next.ActionState == ActionMode.TypingName && next.RenameText == "newName","CSI-u changed rename");
            });
            Run("Key overrides and highlighted-only navigation, commit vs execute", () =>
            {
                var options = Options("""{"KeyMap":{"Ctrl+G":"History","Ctrl+R":"Ignore"},"LiveInsertOnNavigate":false,"EnterBehaviorWhenSelected":"ExecuteHistoryOnly"}""");
                var e = new LineEditor(h, options:options); Type(e,"go"); e.Apply(Pending(e,"gone","going"));
                Press(e,'R',true); Check(e.Menu.Mode == MenuMode.CompletionGrid,"disabled key still activated");
                Press(e,Down); State(e,"go",true); Press(e,Enter); State(e,"gone");
                var hist = new LineEditor(h,options:options); Type(hist,"go"); Press(hist,'G',true); Press(hist,Down);
                State(hist,"go",true); Press(hist,Enter); Check(hist.SubmittedLine == "go recent","history-only execution");
                var x = new LineEditor(h,options:Options("""{"EnterBehaviorWhenSelected":"ConfirmAndExecute","AutoAppendDirectorySeparator":false}"""));
                Type(x,"a"); var q = Pending(x); var dir = new CompletionItem("abc","abc","tip",CompletionResultType.ProviderContainer);
                x.Apply(q.WithItems([dir])); Press(x,Down); State(x,"abc",true); Press(x,Enter); Check(x.SubmittedLine == "abc","execute/dir policy");
                var alt = new LineEditor(h,options:Options("""{"KeyMap":{"Alt+G":"History","Ctrl+Alt+M":"History"}}""")); var vt = new VtInputDecoder(alt);
                foreach (char c in "go\x1bg") vt.Feed(Key(0,c),out _);
                Check(alt.Menu.Mode == MenuMode.HistoryList && alt.Buffer.Text == "go", "legacy VT Alt binding was split into Esc/text");
                foreach (char c in "\x1b\r") vt.Feed(Key(0,c),out _);
                Check(!alt.Finished && alt.Menu.Mode != MenuMode.HistoryList, "legacy ESC CR ignored the bound Ctrl+Alt+M alias");
                var stale = new LineEditor(h,options:options); Type(stale,"a"); stale.Apply(Pending(stale,"abc")); Type(stale,"b"); Press(stale,Tab); State(stale,"ab");
                var hintOpts = Options("""{"EnterBehaviorWhenSelected":"ExecuteHistoryOnly"}""");
                var hintEd = new LineEditor(h,options:hintOpts); Type(hintEd,"go");
                var hintQ = Pending(hintEd).WithItems([new("gone","gone","",CompletionResultType.Command),new("go recent","go recent","History",CompletionResultType.History,new(0,2))]);
                hintEd.Apply(hintQ);
                Press(hintEd,Down);
                Check(Bar(hintOpts,hintEd).Contains("Enter Confirm"),"ExecuteHistoryOnly dropped Enter confirm for regular completion");
                Press(hintEd,Right);
                Check(Bar(hintOpts,hintEd).Contains("Enter Run"),"ExecuteHistoryOnly missed Enter run for history item");
                var execOpts = Options("""{"EnterBehaviorWhenSelected":"ConfirmAndExecute"}""");
                var execEd = new LineEditor(h,options:execOpts); Type(execEd,"go"); execEd.Apply(Pending(execEd,"gone"));
                Press(execEd,Down);
                Check(Bar(execOpts,execEd).Contains("Enter Run") && Bar(execOpts,execEd).Contains("Tab Confirm"),"ConfirmAndExecute missed Enter run hint");
            });
            Run("Stacked sections, focus, hints, colors, glyphs, row/column caps", () =>
            {
                var options = Options("""{"Theme":"Terminal16","Colors":{"Command":"#112233"},"LayoutMode":"StackedSections","GlyphMode":"Ascii","MaxColumns":1,"MaxColumnWidth":8,"MaxRows":4,"ShowHints":false,"ShowTooltips":false}""");
                var e = new LineEditor(h,options:options); Type(e,"go"); var q = Pending(e,"long-completion","second");
                e.Apply(q); var renderer = new TerminalRenderer(options,h);
                string Draw(int rows = 7) => string.Join('\n',renderer.BuildMenuLines(e.Menu,false,50,30,rows,e.FilterText,e.ShowSecondaryHistory));
                string grid = Draw(); Check(grid.IndexOf("History",StringComparison.Ordinal) >= 0 && grid.IndexOf("Completions",StringComparison.Ordinal) > grid.IndexOf("History",StringComparison.Ordinal),"stacked order");
                Check(e.Menu.GridColumns == 1 && e.Menu.VisibleRows <= 4 && grid.Contains("long-...") && grid.All(char.IsAscii) && !grid.Contains("select"),"glyphs, sizes or hints");
                Check(grid.Contains("\x1b[38;2;17;34;51m") && grid.Contains("\x1b[95m"),"theme not used by panel");
                int t = 0; Check(new SyntaxHighlighter("Get-Item", options.Palette).At(0,ref t) == "\x1b[38;2;17;34;51m","syntax theme ignored");
                Press(e,'R',true); Press(e,Down); string list=Draw(5);
                Check(list.Contains("Completions") && list.Contains(" > go recent") && e.Menu.GridColumns == 1 && e.Menu.GetSelectedHistory() == "go recent", "passive grid stole history focus");
                Type(e,"X"); Check(!Draw().Contains("Completions"), "stale passive grid after edit");
            });
            Run("Hidden panel headers use no rows in either focus and leave navigation and tooltips intact", () =>
            {
                foreach (var layout in Enum.GetValues<LayoutMode>())
                {
                    var o = Options("""{"ShowPanelHeaders":false,"MaxRows":2,"MaxColumns":1}"""); o.LayoutMode=layout;
                    bool stacked=layout==LayoutMode.StackedSections;
                    var e=new LineEditor(h,options:o); Type(e,"go"); var pending=Pending(e);
                    e.Apply(pending.WithItems([new("gone","gone","detail",CompletionResultType.Command),new("going","going","",CompletionResultType.Command)]));
                    var renderer=new TerminalRenderer(o,h);
                    string[] Draw(int rows)=>renderer.BuildMenuLines(e.Menu,false,70,30,rows,e.FilterText,e.ShowSecondaryHistory)
                        .Select(s=>TextWidth.WithoutSgr(s).Trim()).ToArray();
                    Check(Draw(1).SequenceEqual(["gone"]),"one row should show the focused completion");
                    Check(Draw(2).SequenceEqual(stacked ? ["go recent","gone"] : new[]{"gone","going"}),"extra header or wrong row budget");
                    Press(e,Down); State(e,"gone",true); var lines=Draw(3);
                    Check(lines.Length==3 && lines[^1].Contains("detail"),"hidden header suppressed the tooltip");
                    Press(e,'R',true); State(e,"go");
                    Check(Draw(1).SequenceEqual(["go recent"]) && Draw(2).SequenceEqual(stacked ? ["go recent","gone"] : new[]{"go recent","go old"}),"wrong history-focus row budget");
                    Press(e,Down); Press(e,Down); State(e,"go old",true); Check(Draw(1).Single().Contains("go old"),"selected history scrolled out of view");
                    Type(e,"!"); Check(e.Menu.Mode==MenuMode.HistoryList && Draw(3).Length==0,"empty history drew a placeholder or left filtering mode");
                }
            });
            Run("Long history labels leave mixed grid columns to regular candidates, with useful suffixes", () =>
            {
                const string query = "git st";
                foreach (var glyph in new[]{GlyphMode.Unicode,GlyphMode.Ascii})
                {
                    var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, GlyphMode=glyph, ShowHints=false, ShowTooltips=false };
                    var store = new HistoryStore(path,o); var specs = new SpecRegistry().Snapshot(o);
                    var fast = new FastCompletion(store,o,specs); var renderer = new TerminalRenderer(o,store);
                    var menu = new MenuState(); CompletionSnapshot Grid() => fast.Complete(new(query,query.Length,1),out _);
                    string Draw(int w) => TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(menu,false,w,30,10,query,true)));
                    menu.UpdateCompletions(Grid()); Draw(100); int wide = menu.GridColumns; Draw(60); int narrow = menu.GridColumns;
                    foreach (var flag in new[]{"--short","--branch","--ignored"}) store.Add("git status " + flag + " -- " + new string('x',45));
                    menu.UpdateCompletions(Grid());
                    foreach (var (w,cols) in new[]{(100,wide),(60,narrow)})
                    {
                        string frame = Draw(w);
                        Check(menu.GridColumns==cols && cols==(w==100 ? 6 : 5), $"long history took over {w}-column grid: {cols} -> {menu.GridColumns}");
                        Check(frame.Contains("status") && frame.Contains("stash") && new[]{"sh","br","ig"}.All(t=>frame.Contains("--"+t)), "missing differing history flags: "+frame);
                        Check(frame.Split('\n').All(s=>TextWidth.GetDisplayWidth(s)<=w) && (glyph!=GlyphMode.Ascii || frame.All(char.IsAscii)),"overflow or wrong truncation glyphs");
                    }
                    // The first differing UTF-16 unit is inside a skin-tone modifier, not a safe label boundary.
                    var unicode=new HistoryStore(path,o); foreach(string hand in new[]{"👍🏼","👍🏽"}) unicode.Add("git status " + hand + new string('x',40));
                    menu.UpdateCompletions(new FastCompletion(unicode,o,specs).Complete(new(query,query.Length,2),out _));
                    string compact = Draw(60);
                    Check(compact.Contains("👍🏼") && compact.Contains("👍🏽"),"left elision split the displayed grapheme");
                }
            });
            Run("Stacked history removes only passive duplicates, fills vacancies, and gives empty sections no rows", () =>
            {
                const string query="git st", other="echo git st older", line="git status --short --untracked-files=all";
                var o = new EditorOptions { LayoutMode=LayoutMode.StackedSections, HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=HistoryDuplicates.None, ShowHints=false, ShowTooltips=false };
                var store = new HistoryStore(path,o); store.Add(other); for (int i=0;i<12;i++) store.Add(line);
                var e = new LineEditor(store,options:o,fast:new(store,o)); var renderer = new TerminalRenderer(o,store);
                string Draw(int rows=8) => TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(e.Menu,false,100,30,rows,e.FilterText,e.ShowSecondaryHistory)));
                Type(e,query); var native=Pending(e,"stage").Copy(replacementIndex: 4, replacementLength: 2);
                string grid=Draw(); Check(grid.Contains("History (1)") && grid.Contains(other) && !grid[..grid.IndexOf("Completions",StringComparison.Ordinal)].Contains(line),"passive history did not backfill after repeated matches");
                Check(!Draw(2).Contains("History") && e.Menu.CurrentItemCount==1,"short panel spent the selectable row on passive history");
                Press(e,'R',true); string list=Draw(); Check(!list.Contains("Completions") && e.Menu.VisibleRows>3 && e.Menu.HistoryItems.Count==13,"empty passive grid reserved history rows or deduped active repeats");
                Press(e,Down); State(e,line,true); Check(e.Apply(native),"late native result rejected");
                list=Draw(); string passive=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(passive.Contains("stage") && !passive.Contains("--short") && e.Menu.GridColumns==1 && e.Menu.GetSelectedHistory()==line,"late passive grid duplicated history or stole focus");
                Press(e,Esc); State(e,query); Draw(); Check(e.Menu.CurrentItemCount==2,"passive projection leaked into restored snapshot");
                Press(e,Down); State(e,line,true); Press(e,Tab); State(e,line);
            });
            Run("Passive dedup uses the complete case-sensitive edit, not the label or a cached query alone", () =>
            {
                const string q="tool ", lower="tool -d Demo", upper="tool -D Demo", other="echo tool elsewhere";
                var o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, LayoutMode=LayoutMode.StackedSections, HistoryCompletion=false, ShowHints=false, ShowTooltips=false };
                var store=new HistoryStore(path,o); foreach(string s in new[]{other,lower,upper}) store.Add(s);
                var e=new LineEditor(store,options:o); var renderer=new TerminalRenderer(o,store);
                string Draw()=>TextWidth.WithoutSgr(string.Join('\n',renderer.BuildMenuLines(e.Menu,e.AwaitingCompletion,100,30,12,e.FilterText,e.ShowSecondaryHistory)));
                Type(e,q); var native=Pending(e); string before=Draw();
                Check(before.Contains("History (3)") && before.Contains(lower) && before.Contains(upper),"disabled history grid lost independent passive history or wrong 3+ count");
                // Both labels are history strings. Only the first replaces the WHOLE draft.
                Check(e.Apply(native.WithItems([new(lower,lower,"",CompletionResultType.History,new(0,q.Length)),
                    new(upper,upper,"",CompletionResultType.History,new(q.Length,0))])),"native history selection fixture rejected");
                string after=Draw(); string top=after[..after.IndexOf("Completions",StringComparison.Ordinal)];
                Check(top.Contains("History (2)") && top.Contains(upper) && !top.Contains(lower),"stale exclusion set, case folding, or excluded a token edit");
                Press(e,'R',true); string list=Draw(); string bottom=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(bottom.Contains(upper) && !bottom.Contains(lower),"non-equivalent provider edit removed from passive grid");
                // The Ctrl+R list is capped; an older fast entry outside it still belongs in the passive grid.
                o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=HistoryDuplicates.None, LayoutMode=LayoutMode.StackedSections, NativeCompletion=false, ShowHints=false };
                store=new HistoryStore(path,o); store.Add(lower); for(int i=0;i<81;i++) store.Add(upper);
                e=new LineEditor(store,options:o,fast:new(store,o)); renderer=new TerminalRenderer(o,store); Type(e,q); e.FlushRequest(_=>throw new Exception());
                Press(e,'R',true); list=Draw(); bottom=list[list.IndexOf("Completions",StringComparison.Ordinal)..];
                Check(e.Menu.HistoryItems.Count==80 && bottom.Contains(lower) && !bottom.Contains(upper),"blanket-filtered older distinct history or altered the active list");
            });
            Run("Pure history gets wide cells; reflow on native arrival preserves the selected full edit and Esc", () =>
            {
                foreach (bool live in new[]{true,false})
                {
                    const string query="tool "; var o=new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, LiveInsertOnNavigate=live, ShowHints=false, ShowTooltips=false };
                    var store=new HistoryStore(path,o); string oldest="tool 界面\n"+new string('z',45); store.Add(oldest);
                    for(int i=1;i<6;i++) store.Add($"tool 界面{i} "+new string('x',45));
                    var e=new LineEditor(store,options:o,fast:new(store,o)); var renderer=new TerminalRenderer(o,store);
                    void Draw()=>renderer.BuildMenuLines(e.Menu,false,100,30,2,e.FilterText,e.ShowSecondaryHistory);
                    Type(e,query); var native=Pending(e,"other"); Draw(); Check(e.Menu.GridColumns==2,"all-history grid lost wide cells");
                    Press(e,Tab,shift:true); Draw(); var picked=e.Menu.GetSelectedCompletion(); Check(picked?.CompletionText==oldest && e.Menu.ScrollTopRow==2,"history scrolling lost oldest entry");
                    Check(e.Apply(native),"native rejected"); Draw(); State(e,live?oldest:query,true);
                    Check(e.Menu.GridColumns==6 && e.Menu.ScrollTopRow==0 && ReferenceEquals(picked,e.Menu.GetSelectedCompletion()),"column change moved selection");
                    Press(e,Esc); State(e,query); Press(e,Tab,shift:true); Press(e,Left); Press(e,Tab); State(e,oldest);
                }
            });
            Run("History filtering before persistence, memory-only/disabled, limits, dedup and fuzzy lookup", () =>
            {
                var o = Options("""{"MaxHistory":3,"SkipCommands":["^skip"],"MemoryOnlyCommands":["private"],"HistoryDuplicates":"All","HistoryMatch":"Fuzzy"}""");
                var store = new HistoryStore(path,o); store.Add("skip secret"); store.Add("write-public"); store.Add("my private"); store.Add("write-public"); store.Add("line\ncommand");
                Check(store.RecallNewestFirst().SequenceEqual(new[]{"line\ncommand","write-public","my private"}),"history cap/order/duplicate");
                Check(store.Search("wbc").Single() == "write-public" && !store.Search("skip").Any(),"history matching/filter");
                var disk = File.ReadLines(path).Select(l=>JsonSerializer.Deserialize<string>(l)).ToList();
                Check(!disk.Contains("my private") && !disk.Contains("skip secret") && disk[^1] == "line\ncommand","filtered value reached disk");
                long size = new FileInfo(path).Length; var memory = Options("""{"HistoryMode":"MemoryOnly"}"""); store.SetPolicy(memory);
                Check(store.Search("").Count == 0,"memory mode read disk"); store.Add("memory"); Check(store.Search("").Single() == "memory","memory-only did not recall");
                store.SetPolicy(Options("""{"HistoryMode":"Disabled"}""")); store.Add("off"); Check(store.Search("").Count == 0 && new FileInfo(path).Length == size,"disabled or memory mode wrote disk");
            });
            Run("History identity is case-sensitive in recall, Ctrl+R and fast completion", () =>
            {
                const string lower = "git branch -d demo", upper = "git branch -D demo", query = "GIT BR";
                foreach (var policy in Enum.GetValues<HistoryDuplicates>())
                {
                    var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryDuplicates=policy, NativeCompletion=false };
                    var store = new HistoryStore(path,o);
                    string[] executions = [lower,upper,upper,lower];
                    foreach (string command in executions) store.Add(command);
                    string[] expected = policy == HistoryDuplicates.None ? executions.Reverse().ToArray() : [lower,upper];
                    Check(store.RecallNewestFirst().SequenceEqual(expected), $"arrow recall identity: {policy}");
                    var e = new LineEditor(store,options:o,fast:new(store,o)); Type(e,query);
                    e.FlushRequest(_=>throw new Exception("unexpected native request"));
                    Check(e.Menu.Completions!.Items.Select(i=>i.CompletionText).SequenceEqual([lower,upper]), $"duplicate or lost fast edit: {policy}");
                    Press(e,'R',true); State(e,query);
                    Check(e.Menu.HistoryItems.SequenceEqual(expected), $"Ctrl+R lost original casing or repetition: {policy}");
                    Press(e,Down); Press(e,Down); State(e,upper,true); Press(e,Esc); State(e,query);
                }
            });
            Run("Ranked history matches and bounded prefix candidates keep newest original spellings", () =>
            {
                var o = new EditorOptions { HistoryMode=HistoryMode.MemoryOnly, HistoryMatch=HistoryMatch.Fuzzy };
                var store = new HistoryStore(path,o);
                foreach (string s in new[]{"Ab-old","a..b","x ab","AB-old","ab-new","x ab","x a..b","miss"}) store.Add(s);
                string[] ranked = ["ab-new","AB-old","Ab-old","x ab","x a..b","a..b"];
                foreach (int limit in new[]{0,1,3,4,5,80})
                    Check(store.Search("aB",limit).SequenceEqual(ranked.Take(limit)), $"rank/dedup at limit {limit}");
                store.Add("probe oldest");
                for (int i=0; i<511; i++) store.Add($"unrelated {i}");
                Check(store.CompletionPrefixes("PROBE").SequenceEqual(["probe oldest"]), "missed 512th entry");
                store.Add("one more"); Check(store.CompletionPrefixes("PROBE").Count == 0, "scanned beyond 512 entries");
                for (int i=0; i<7; i++) store.Add($"probe {i}");
                Check(store.CompletionPrefixes("PROBE").SequenceEqual(Enumerable.Range(1,6).Reverse().Select(i=>$"probe {i}")), "fast candidate limit/order");
            });
            Run("Bounded history index survives policy changes, eviction, filtering and JSONL reload", () =>
            {
                string[] seed = ["\"old\"","\"B\"","bad-json","\"b\"","\"skip-old\"","\"B\"","null","\"line\\r\\nnext\""];
                File.WriteAllLines(path,seed); // This replay owns the temporary journal.
                var bytes = File.ReadAllBytes(path);
                var store = new HistoryStore(path,Options("""{"HistoryDuplicates":"None"}"""));
                void Expect(params string[] items) => Check(store.RecallNewestFirst().SequenceEqual(items), "wrong retained history: " + string.Join(" | ",items));
                Expect("line\nnext","B","skip-old","b","B","old");
                var all = Options("""{"HistoryDuplicates":"All","MaxHistory":3,"SkipCommands":["^skip"]}""");
                store.SetPolicy(all); Expect("line\nnext","B","b");
                Check(File.ReadAllBytes(path).SequenceEqual(bytes),"loading or changing retention rewrote the journal");
                foreach (string s in new[]{"b","b","new","B","skip-new"}) store.Add(s);
                Expect("B","new","b");
                Check(File.ReadAllLines(path).SequenceEqual(seed.Concat(["\"b\"","\"new\"","\"B\""])),"moved vs consecutive repeat append semantics");
                Check(new HistoryStore(path,all).RecallNewestFirst().SequenceEqual(store.RecallNewestFirst()),"reload order changed");
                store.SetPolicy(Options("""{"HistoryDuplicates":"All","MaxHistory":2,"SkipCommands":["^new$"]}""")); Expect("B","b");
                store.SetPolicy(Options("""{"HistoryDuplicates":"All","MaxHistory":1}""")); Expect("B");
                store.Add("new"); Expect("new"); store.Add("b"); Expect("b"); // Reinsert both a filtered and a trimmed node.
                bytes = File.ReadAllBytes(path);
                store.SetPolicy(Options("""{"HistoryMode":"MemoryOnly","HistoryDuplicates":"All"}""")); Expect();
                store.Add("b"); store.Add("private");
                store.SetPolicy(Options("""{"HistoryMode":"MemoryOnly","HistoryDuplicates":"None"}"""));
                store.Add("private"); Expect("private","private","b");
                store.SetPolicy(all); Expect("b","new","B");
                Check(File.ReadAllBytes(path).SequenceEqual(bytes),"memory-only records or policy changes reached disk");
            });
            return passed.ToArray();
        }
        finally { File.Delete(path); }
    }
}
