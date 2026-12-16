using System.Numerics;

namespace GatherBuddy.Gui;

/// <summary>A standalone native window that docks beside Navigation as one of its pages.</summary>
internal interface IDockedPage
{
    bool IsOpen { get; }
    string NavigationPageId { get; }
    bool TryGetBounds(out Vector2 position, out Vector2 size);
    void MoveTo(Vector2 position);
    void Close();
}
