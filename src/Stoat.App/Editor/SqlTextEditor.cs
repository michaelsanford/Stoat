using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using AvaloniaEdit;
using AvaloniaEdit.Editing;

namespace Stoat.App.Editor;

/// <summary>
/// AvaloniaEdit's editor with a text area that screen readers can read. AvaloniaEdit ships no automation peer, so its
/// text area was a nameless control with no text: Narrator said nothing about the query. Styled as a plain
/// <see cref="TextEditor"/>.
/// </summary>
public sealed class SqlTextEditor : TextEditor
{
    public SqlTextEditor()
        : base(new SqlTextArea())
    {
    }

    protected override Type StyleKeyOverride => typeof(TextEditor);
}

/// <summary>The editor's text area, exposed as an edit control whose value is the query text.</summary>
public sealed class SqlTextArea : TextArea
{
    protected override Type StyleKeyOverride => typeof(TextArea);

    protected override AutomationPeer OnCreateAutomationPeer() => new SqlTextAreaAutomationPeer(this);

    private sealed class SqlTextAreaAutomationPeer(SqlTextArea owner) : ControlAutomationPeer(owner), IValueProvider
    {
        // Enough for any query a person would have read aloud; a huge script is cut rather than sent whole.
        private const int MaxSpokenChars = 20_000;

        public bool IsReadOnly => ((SqlTextArea)Owner).IsReadOnly;

        public string? Value
        {
            get
            {
                var text = ((SqlTextArea)Owner).Document?.Text ?? string.Empty;
                return text.Length <= MaxSpokenChars ? text : text[..MaxSpokenChars];
            }
        }

        public void SetValue(string? value)
        {
            if (((SqlTextArea)Owner).Document is { } document && !IsReadOnly)
            {
                document.Text = value ?? string.Empty;
            }
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;

        protected override string GetClassNameCore() => "SqlEditor";

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}
