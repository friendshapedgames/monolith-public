using Godot;
using Range = Godot.Range;

namespace SecretPlanGodot.Core;

public static class ControlExtensions
{
    public static void SetFocusNeighbors(this Control self, NavigationNeighbor top, NavigationNeighbor right,
        NavigationNeighbor bottom,
        NavigationNeighbor left)
    {
        self.SetFocusNeighbor(Side.Top, top.GetPath(self));
        self.SetFocusNeighbor(Side.Left, left.GetPath(self));
        self.SetFocusNeighbor(Side.Right, right.GetPath(self));
        self.SetFocusNeighbor(Side.Bottom, bottom.GetPath(self));
    }

    public static bool IsInteractive(this Control? self)
    {
        if (!self.IsValidAndInsideTree())
        {
            return false;
        }

        return self is BaseButton or LineEdit or TextEdit or Range;
    }

    /// <summary>
    ///     True if a vertical pan gesture over this control would scroll it, or a control it's inside of, without our help.
    /// </summary>
    public static bool IsInsidePanScrollableControl(this Control? self)
    {
        for (Node? node = self; node != null; node = node.GetParent())
        {
            // Controls that ignore the mouse don't hear gestures either
            if (node is Control { MouseFilter: not Control.MouseFilterEnum.Ignore } control &&
                control.ScrollsFromPanGestures())
            {
                return true;
            }
        }

        return false;
    }

    private static bool ScrollsFromPanGestures(this Control self)
    {
        if (self is Tree)
        {
            // Tree doesn't expose its scroll bar, so assume it has something to scroll
            return true;
        }

        var scrollBar = self switch
        {
            ScrollContainer scrollContainer => scrollContainer.GetVScrollBar(),
            RichTextLabel { ScrollActive: true } richTextLabel => richTextLabel.GetVScrollBar(),
            TextEdit textEdit => textEdit.GetVScrollBar(),
            ItemList itemList => itemList.GetVScrollBar(),
            _ => null
        };

        return scrollBar != null && scrollBar.MaxValue > scrollBar.Page;
    }
}