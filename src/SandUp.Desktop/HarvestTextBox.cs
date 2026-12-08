using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class HarvestTextBox : RichTextBox
{
    internal sealed record Draft(string Notes, ImmutableArray<HarvestField> NoteFields, ImmutableArray<TaskHarvest> Harvests);
    private sealed record Part(TextPointer Start, TextPointer End, string Text, HarvestField? Field = null,
        TaskHarvest? Task = null, bool Splittable = false, Span? TaskScope = null);
    private sealed record TaskMarker(Guid Id, Guid? TaskId, string TaskName);

    private const string FieldTag = "harvest-field:";
    private const string TaskTag = "harvest-task:";
    private const string TaskScopeTag = "harvest-task-scope";
    private const string TaskEndTag = "harvest-task-end";
    private static readonly Brush FieldHighlight = UiTheme.Paint("#42514C");
    private static readonly Brush TaskHighlight = UiTheme.Paint("#3B4A42");
    private static readonly Brush FieldInk = UiTheme.Paint("#8AD6BD");
    private readonly Func<TaskHarvest, string> taskLabel;
    private Draft? loadedDraft;
    private bool loading;

    public string Text
    {
        get => string.Concat(Parts().Select(part => part.Text));
        set => SetContent(new(value, [], []));
    }

    public int CaretIndex
    {
        get => OffsetAt(CaretPosition);
        set => CaretPosition = PositionAt(value);
    }

    public HarvestTextBox(string name, Func<TaskHarvest, string> taskLabel)
    {
        this.taskLabel = taskLabel;
        MinHeight = 76;
        MaxHeight = 240;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        AcceptsReturn = true;
        SetResourceReference(StyleProperty, "JournalHarvestTextBox");
        AutomationProperties.SetName(this, name);
        Document.PagePadding = new Thickness(0);
        var paragraphStyle = new Style(typeof(Paragraph));
        paragraphStyle.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0)));
        Document.Resources.Add(typeof(Paragraph), paragraphStyle);
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, e) => CopyPlainText(e, cut: false), CanCopy));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (_, e) => CopyPlainText(e, cut: true), CanCopy));
        CommandManager.AddPreviewExecutedHandler(this, OnPreviewEditingCommand);
        DataObject.AddPastingHandler(this, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) e.CancelCommand();
            else if (Selection.IsEmpty && TaskAt(CaretPosition) is { } scope && AtTaskEnd(scope, CaretPosition))
            {
                e.CancelCommand();
                AppendTaskText(scope, text);
            }
            else e.FormatToApply = DataFormats.UnicodeText;
        });
    }

    public Draft Read()
    {
        if (loadedDraft is { } saved) return saved;
        var notes = new StringBuilder();
        var overallFields = ImmutableArray.CreateBuilder<HarvestField>();
        var records = ImmutableArray.CreateBuilder<TaskHarvest>();
        var taskText = new StringBuilder();
        var taskFields = ImmutableArray.CreateBuilder<HarvestField>();
        TaskHarvest? active = null;
        Span? activeScope = null;
        foreach (var part in Parts())
        {
            if (part.TaskScope != activeScope) FinishTask();
            if (part.Task is { } task)
            {
                FinishTask();
                active = task with { NoteOffset = notes.Length };
                activeScope = part.TaskScope;
                continue;
            }
            var text = active is null ? notes : taskText;
            var fields = active is null ? overallFields : taskFields;
            if (part.Field is { } field) fields.Add(field with { Offset = text.Length });
            text.Append(part.Text);
        }
        FinishTask();
        return new(notes.ToString(), overallFields.ToImmutable(), records.ToImmutable());

        void FinishTask()
        {
            if (active is not { } task) return;
            records.Add(task with { Text = taskText.ToString(), Fields = taskFields.ToImmutable() });
            active = null;
            activeScope = null;
            taskText.Clear();
            taskFields.Clear();
        }
    }

    public void SetContent(Draft saved)
    {
        var existing = Read();
        if (existing.Notes == saved.Notes && existing.NoteFields.SequenceEqual(saved.NoteFields) &&
            existing.Harvests.SequenceEqual(saved.Harvests)) return;
        loading = true;
        bool undoEnabled = IsUndoEnabled;
        IsUndoEnabled = false;
        BeginChange();
        try
        {
            Document.Blocks.Clear();
            var paragraph = new Paragraph();
            Document.Blocks.Add(paragraph);
            int offset = 0;
            foreach (var record in saved.Harvests.Where(record => record.NoteOffset.HasValue).OrderBy(record => record.NoteOffset))
            {
                int anchor = record.NoteOffset!.Value;
                AddOverallText(offset, anchor);
                AddTask(record);
                offset = anchor;
            }
            AddOverallText(offset, saved.Notes.Length);
            foreach (var record in saved.Harvests.Where(record => record.NoteOffset is null))
            {
                if (paragraph.Inlines.Count > 0)
                {
                    paragraph = new Paragraph();
                    Document.Blocks.Add(paragraph);
                }
                AddTask(record);
            }
            loadedDraft = saved;

            void AddTask(TaskHarvest record)
            {
                var scope = TaskSpan(record);
                paragraph.Inlines.Add(scope);
                FillText(record.Text, record.Fields,
                    text => scope.Inlines.Add(new Run(text)),
                    field => scope.Inlines.Add(InlineToken(FieldView(field, inTask: true))));
                AddTaskEnd(scope);
            }

            void AddOverallText(int start, int end) => FillText(saved.Notes, saved.NoteFields, AddParagraphs,
                field => paragraph.Inlines.Add(InlineToken(FieldView(field))), start, end);

            void AddParagraphs(string text)
            {
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] != '\n') continue;
                    bool crlf = i > start && text[i - 1] == '\r';
                    int end = crlf ? i - 1 : i;
                    if (end > start) paragraph.Inlines.Add(new Run(text[start..end]));
                    paragraph = new Paragraph { Tag = crlf ? "\r\n" : "\n" };
                    Document.Blocks.Add(paragraph);
                    start = i + 1;
                }
                if (start < text.Length) paragraph.Inlines.Add(new Run(text[start..]));
            }
        }
        finally
        {
            EndChange();
            IsUndoEnabled = undoEnabled;
            loading = false;
        }
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        if (!loading) loadedDraft = null;
        base.OnTextChanged(e);
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (e.Handled || e.Text.Length == 0 || !Selection.IsEmpty ||
            TaskAt(CaretPosition) is not { } scope || !AtTaskEnd(scope, CaretPosition)) return;
        AppendTaskText(scope, e.Text);
        e.Handled = true;
    }

    private void OnPreviewEditingCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != EditingCommands.EnterParagraphBreak && e.Command != EditingCommands.EnterLineBreak &&
            e.Command != EditingCommands.Backspace && e.Command != EditingCommands.Delete) return;
        if (!Selection.IsEmpty || TaskAt(CaretPosition) is not { } scope) return;
        if (e.Command == EditingCommands.EnterParagraphBreak)
            Selection.Select(scope.ElementEnd, scope.ElementEnd);
        else if (e.Command == EditingCommands.EnterLineBreak && AtTaskEnd(scope, CaretPosition))
        {
            AppendTaskText(scope, "\n");
            e.Handled = true;
        }
        else if (TaskEnd(scope) is { } end && AtTaskEnd(scope, CaretPosition))
        {
            if (e.Command == EditingCommands.Delete) Selection.Select(scope.ElementEnd, scope.ElementEnd);
            else if (e.Command == EditingCommands.Backspace && CaretPosition.CompareTo(end.ElementStart) > 0)
                Selection.Select(end.ElementStart, end.ElementStart);
        }
    }

    private void AppendTaskText(Span scope, string text)
    {
        BeginChange();
        try
        {
            var end = TaskEnd(scope);
            if ((end?.PreviousInline ?? scope.Inlines.LastInline) is not Run run)
            {
                run = new Run(text);
                AddBeforeTaskEnd(scope, run);
            }
            else run.ContentEnd.InsertTextInRun(text);
            Selection.Select(run.ContentEnd, run.ContentEnd);
        }
        finally { EndChange(); }
    }

    public (int Offset, string Text) TextBeforeCaret()
    {
        var text = new StringBuilder();
        var caret = CaretPosition;
        int offset = 0;
        foreach (var part in Parts())
        {
            if (caret.CompareTo(part.Start) <= 0) break;
            int length = caret.CompareTo(part.End) >= 0 ? part.Text.Length
                : part.Splittable ? part.Start.GetOffsetToPosition(caret) : 0;
            offset += length;
            if (part.Splittable) text.Append(part.Text.AsSpan(0, length));
            else text.Clear();
            if (caret.CompareTo(part.End) < 0) break;
        }
        return (offset - text.Length, text.ToString());
    }

    public void InsertTask(TaskHarvest record, int start, int end)
    {
        BeginChange();
        try
        {
            Selection.Select(PositionAt(start), PositionAt(end));
            var previous = TaskAt(Selection.Start);
            if (!Selection.IsEmpty) Selection.Text = "";
            var position = previous?.Parent is not null ? previous.ElementEnd : EnsureParagraph(Selection.Start);
            var scope = TaskSpan(record, position);
            var boundary = AddTaskEnd(scope);
            var caret = boundary.ElementStart.GetPositionAtOffset(0, LogicalDirection.Forward)!;
            Selection.Select(caret, caret);
        }
        finally { EndChange(); }
        Focus();
    }

    public void InsertField(HarvestField field, TextPointer start, TextPointer end)
    {
        BeginChange();
        try
        {
            Selection.Select(start, end);
            var scope = TaskAt(Selection.Start);
            if (!Selection.IsEmpty) Selection.Text = "";
            var position = EnsureParagraph(Selection.Start);
            if (scope?.Parent is null || TaskLabelToken(scope) is null) scope = null;
            var view = FieldView(field, scope is not null);
            InlineUIContainer inserted;
            if (scope is not null && AtTaskEnd(scope, position))
            {
                inserted = InlineToken(view);
                AddBeforeTaskEnd(scope, inserted);
            }
            else
            {
                inserted = new InlineUIContainer(view, position) { BaselineAlignment = BaselineAlignment.Center };
            }
            var caret = inserted.ElementEnd.GetPositionAtOffset(0, LogicalDirection.Backward)!;
            Selection.Select(caret, caret);
        }
        finally { EndChange(); }
        Focus();
    }

    public void RefreshTaskLabels()
    {
        foreach (var part in Parts())
            if (part.Task is { } task && part.Start.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: TextBlock label })
                label.Text = taskLabel(task);
    }

    public bool KeepCaretForMenu(TextPointer position) =>
        Selection.IsEmpty && TaskAt(CaretPosition) is not null && OffsetAt(position) == CaretIndex;

    private void Copy(bool cut)
    {
        if (Selection.IsEmpty) return;
        var selected = Text[OffsetAt(Selection.Start)..OffsetAt(Selection.End)];
        if (selected.Length != 0) Clipboard.SetText(selected);
        if (cut) Selection.Text = "";
    }

    public static void ShowSaved(TextBlock view, string text, ImmutableArray<HarvestField> fields)
    {
        if (fields.IsEmpty)
        {
            view.Text = text;
            return;
        }
        FillText(text, fields, plain => view.Inlines.Add(new Run(plain)),
            field => view.Inlines.Add(new Run(field.DisplayText) { Background = FieldHighlight, Foreground = FieldInk,
                FontWeight = FontWeights.SemiBold }));
    }

    private static InlineUIContainer InlineToken(TextBlock view) => new(view) { BaselineAlignment = BaselineAlignment.Center };

    private TextPointer EnsureParagraph(TextPointer position)
    {
        if (position.Paragraph is not null) return position;
        var paragraph = new Paragraph();
        Document.Blocks.Add(paragraph);
        return paragraph.ContentStart;
    }

    private Span TaskSpan(TaskHarvest task, TextPointer? position = null)
    {
        var marker = InlineToken(TaskView(task));
        var scope = position is null ? new Span(marker) : new Span(marker, position);
        scope.Tag = TaskScopeTag;
        scope.Background = TaskHighlight;
        return scope;
    }

    private static Span? TaskAt(TextPointer position)
    {
        // At an inline boundary WPF may normalize the caret into the following run.
        for (var cursor = position; cursor is not null; cursor = cursor.GetNextContextPosition(LogicalDirection.Backward))
        {
            for (var parent = cursor.Parent; parent is Inline inline; parent = inline.Parent)
                if (inline is Span { Tag: TaskScopeTag } scope && TaskLabelToken(scope) is { } marker &&
                    position.CompareTo(marker.ElementEnd) >= 0) return scope;
            if (cursor.GetAdjacentElement(LogicalDirection.Backward) is Span { Tag: TaskScopeTag } previous &&
                TaskLabelToken(previous) is not null) return previous;
            if (cursor.GetPointerContext(LogicalDirection.Backward) is TextPointerContext.Text or TextPointerContext.EmbeddedElement ||
                cursor.GetAdjacentElement(LogicalDirection.Backward) is Paragraph) break;
        }
        return null;
    }

    private static InlineUIContainer? TaskLabelToken(Span scope) => scope.Inlines.OfType<InlineUIContainer>()
        .FirstOrDefault(inline => inline.Child is TextBlock { Tag: string tag } && tag.StartsWith(TaskTag, StringComparison.Ordinal));

    private static InlineUIContainer AddTaskEnd(Span scope)
    {
        // Keep the insertion point between two inlines so WPF and IME input stay inside the task.
        var end = new InlineUIContainer(new Border { Width = 0, Height = 0, Tag = TaskEndTag, IsHitTestVisible = false });
        scope.Inlines.Add(end);
        return end;
    }

    private static InlineUIContainer? TaskEnd(Span scope) =>
        scope.Inlines.LastInline is InlineUIContainer { Child: Border { Tag: TaskEndTag } } end ? end : null;

    private static void AddBeforeTaskEnd(Span scope, Inline inline)
    {
        if (TaskEnd(scope) is { } end) scope.Inlines.InsertBefore(end, inline);
        else scope.Inlines.Add(inline);
    }

    private static bool AtTaskEnd(Span scope, TextPointer position)
    {
        var last = TaskEnd(scope)?.PreviousInline ?? scope.Inlines.LastInline;
        var boundary = last is Run run ? run.ContentEnd : last?.ElementEnd ?? scope.ContentEnd;
        return position.CompareTo(boundary) >= 0;
    }

    private static TextBlock FieldView(HarvestField field, bool inTask = false) => new()
    {
        Text = field.DisplayText, Tag = FieldTag + JsonSerializer.Serialize(field), IsHitTestVisible = false,
        Foreground = FieldInk, FontWeight = FontWeights.SemiBold, Background = inTask ? TaskHighlight : FieldHighlight,
        Padding = inTask ? new Thickness(0) : new Thickness(2, 0, 2, 0)
    };

    private TextBlock TaskView(TaskHarvest task) => new()
    {
        Text = taskLabel(task), Tag = TaskTag + JsonSerializer.Serialize(new TaskMarker(task.Id, task.TaskId, task.TaskName)),
        IsHitTestVisible = false,
        Background = TaskHighlight
    };

    // WPF saves deleted inline controls as XAML for Undo. Keep their metadata in a serializable string.
    private static T? ReadTag<T>(TextBlock label, string prefix) where T : class =>
        label.Tag is string tag && tag.StartsWith(prefix, StringComparison.Ordinal)
            ? JsonSerializer.Deserialize<T>(tag[prefix.Length..]) : null;

    private static TaskHarvest? ReadTaskMarker(TextBlock label) =>
        ReadTag<TaskMarker>(label, TaskTag) is { } task ? new(task.Id, task.TaskId, task.TaskName, "") : null;

    private static void FillText(string text, ImmutableArray<HarvestField> fields, Action<string> addText,
        Action<HarvestField> addField, int start = 0, int? end = null)
    {
        int limit = end ?? text.Length;
        int offset = start;
        foreach (var field in fields)
        {
            if (field.Offset < start) continue;
            if (field.Offset >= limit) break;
            if (field.Offset > offset) addText(text[offset..field.Offset]);
            addField(field);
            offset = field.Offset + field.DisplayText.Length;
        }
        if (offset < limit) addText(text[offset..limit]);
    }

    private int OffsetAt(TextPointer position)
    {
        int offset = 0;
        foreach (var part in Parts())
        {
            if (position.CompareTo(part.Start) <= 0) break;
            if (position.CompareTo(part.End) < 0)
                return part.Splittable ? offset + part.Start.GetOffsetToPosition(position) : offset;
            offset += part.Text.Length;
        }
        return offset;
    }

    private TextPointer PositionAt(int offset)
    {
        foreach (var part in Parts())
        {
            if (offset <= 0) return part.Start;
            if (offset == part.Text.Length) return part.End;
            if (offset < part.Text.Length)
                return part.Splittable ? part.Start.GetPositionAtOffset(offset)! : part.Start;
            offset -= part.Text.Length;
        }
        return (Document.Blocks.LastBlock as Paragraph)?.ContentEnd ?? Document.ContentStart;
    }

    private IEnumerable<Part> Parts()
    {
        Paragraph? previous = null;
        foreach (var paragraph in Document.Blocks.OfType<Paragraph>())
        {
            if (previous is not null)
                yield return new(previous.ContentEnd, paragraph.ContentStart, paragraph.Tag is "\r\n" ? "\r\n" : "\n");
            foreach (var part in Parts(paragraph.Inlines)) yield return part;
            previous = paragraph;
        }
    }

    private static IEnumerable<Part> Parts(InlineCollection inlines, Span? scope = null)
    {
        foreach (var inline in inlines)
            switch (inline)
            {
                case Run run when run.Text.Length > 0:
                    yield return new(run.ContentStart, run.ContentEnd, run.Text, Splittable: true, TaskScope: scope);
                    break;
                case LineBreak line:
                    yield return new(line.ContentStart, line.ElementEnd, "\n", TaskScope: scope);
                    break;
                case InlineUIContainer { Child: TextBlock label } token:
                    if (ReadTag<HarvestField>(label, FieldTag) is { } field)
                        yield return new(token.ElementStart, token.ElementEnd, field.DisplayText, Field: field, TaskScope: scope);
                    else if (ReadTaskMarker(label) is { } task)
                        yield return new(token.ElementStart, token.ElementEnd, label.Text, Task: task, TaskScope: scope);
                    break;
                case Span span:
                    foreach (var part in Parts(span.Inlines, span.Tag is TaskScopeTag ? span : scope)) yield return part;
                    break;
            }
    }

    private void CanCopy(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = !Selection.IsEmpty;
        e.Handled = true;
    }

    private void CopyPlainText(ExecutedRoutedEventArgs e, bool cut)
    {
        e.Handled = true;
        try { Copy(cut); }
        catch (Exception error) when (error is ExternalException or UnauthorizedAccessException)
        {
            ErrorLog.Report("journal.harvest.clipboard", error);
        }
    }
}
