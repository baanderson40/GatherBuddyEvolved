using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;

namespace GatherBuddy.Gui;

/// <summary>
/// A dialog in the game's own window styling: the window frame and gradient, an embossed heading, wrapped body text, an
/// optional text field, and one or two buttons centred as a pair of equal width. The window that hosts it adds it with its
/// other nodes and decides when it shows; the dialog only draws and reports Enter, Escape and the buttons.
/// </summary>
internal sealed class DialogPanel : ResNode
{
    // The stock Yes/No prompt: text at X 28, Y 22, Axis 14, white with a black edge, top left.
    private const float Margin = 28;
    private const float ButtonWidth = 104;
    private const float ButtonHeight = 28;
    private const float ButtonGap = 10;
    private const float BottomMargin = 14;
    private static readonly Vector4 TextColor = Vector4.One;
    private static readonly Vector4 BodyColor = Vector4.One;
    private static readonly Vector4 Outline = new(0, 0, 0, 1);
    private const float TopMargin = 22;
    private const float Gap = 12;
    private const float LineHeight = 17;
    private readonly WindowFrameNode _frame;
    private readonly bool _autoSize;
    private float _buttonsY;
    private readonly TextNode _title;
    private readonly TextNode _message;
    private readonly List<TextButtonNode> _buttons = [];

    public DialogPanel(Vector2 size, bool withInput, Vector2 parked)
    {
        Position = parked;
        Size = size;
        IsVisible = false;
        _autoSize = withInput;
        _frame = new WindowFrameNode { Size = size };
        _frame.AttachNode(this);
        _buttonsY = size.Y - ButtonHeight - BottomMargin;

        _title = Text(new Vector2(Margin, 22), new Vector2(size.X - Margin * 2, 18), 14, TextColor);
        _title.AttachNode(this);
        _message = Text(new Vector2(Margin, 42), new Vector2(size.X - Margin * 2, 40), 14, BodyColor);
        _message.TextFlags = TextFlags.Emboss | TextFlags.WordWrap | TextFlags.MultiLine;
        _message.AttachNode(this);
        if (withInput)
        {
            Input = new TextInputNode { Position = new Vector2(Margin, 64), Size = new Vector2(size.X - Margin * 2, 28) };
            Input.CurrentTextNode.TextColor = Vector4.One;
            Input.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
            Input.OnInputReceived = value => Value = value.ExtractText().Trim();
            Input.OnInputComplete = value =>
            {
                Value = value.ExtractText().Trim();
                OnEnter?.Invoke();
            };
            Input.OnEscapeEntered = () => OnEscape?.Invoke();
            Input.AttachNode(this);
        }

        for (var i = 0; i < 2; i++)
        {
            var button = new TextButtonNode { TextFlags = TextFlags.Emboss, FontSize = 14, Size = new Vector2(ButtonWidth, ButtonHeight), IsVisible = false };
            button.AttachNode(this);
            _buttons.Add(button);
        }
    }

    /// <summary>The text field, if the dialog has one.</summary>
    public TextInputNode? Input { get; }

    /// <summary>What is typed in the field, trimmed.</summary>
    public string Value { get; private set; } = string.Empty;

    public bool AsksName => Input?.IsVisible == true;

    public Action? OnEnter { get; set; }

    public Action? OnEscape { get; set; }

    /// <summary>Sets what the dialog says. An initial text of null shows no field; any other text shows it, starting from that text.</summary>
    public void Setup(string title, string? message, string? initialText)
    {
        _title.String = title;
        _message.String = message ?? string.Empty;
        _message.IsVisible = message != null;
        var asksName = initialText != null && Input != null;
        if (Input != null)
        {
            Input.IsVisible = asksName;
            Value = initialText ?? string.Empty;
            Input.SetValueSilent(Value);
        }

        if (!_autoSize)
        {
            // A fixed-size panel: the message goes under the prompt line, the buttons stay at the bottom.
            _message.Y = 42;
            _message.Height = Math.Max(20, Height - 42 - ButtonHeight - BottomMargin - 8);
            _buttonsY = Height - ButtonHeight - BottomMargin;
            return;
        }

        // The panel is as tall as what is in it, with the same gap between the prompt, the field and the buttons.
        _title.Y = TopMargin;
        var y = TopMargin + _title.Height;
        if (message != null)
        {
            var perLine = Math.Max(10, (int)((Width - Margin * 2) / 7.2f));
            var lines = Math.Max(1, (message.Length + perLine - 1) / perLine);
            _message.Y = y + 6;
            _message.Height = lines * LineHeight;
            y = _message.Y + _message.Height;
        }

        if (asksName)
        {
            Input!.Y = y + Gap;
            y = Input.Y + Input.Height;
        }

        _buttonsY = y + Gap + 2;
        var height = _buttonsY + ButtonHeight + TopMargin - 2;
        Height = height;
        _frame.Size = new Vector2(Width, height);
    }

    /// <summary>Puts the buttons at the bottom, centred as a pair of equal width.</summary>
    public void SetButtons(params (string Label, Action Action)[] actions)
    {
        var count = Math.Min(actions.Length, _buttons.Count);
        var total = count * ButtonWidth + Math.Max(0, count - 1) * ButtonGap;
        var x = (Width - total) / 2;
        for (var i = 0; i < _buttons.Count; i++)
        {
            var button = _buttons[i];
            button.IsVisible = i < count;
            if (i >= count)
            {
                continue;
            }

            button.String = actions[i].Label;
            button.OnClick = actions[i].Action;
            button.Position = new Vector2(x + i * (ButtonWidth + ButtonGap), _buttonsY);
        }
    }

    private static TextNode Text(Vector2 position, Vector2 size, uint fontSize, Vector4 color)
        => new()
        {
            Position = position, Size = size, FontType = FontType.Axis, FontSize = fontSize, AlignmentType = AlignmentType.TopLeft,
            TextColor = color, TextOutlineColor = Outline, TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
        };
}
