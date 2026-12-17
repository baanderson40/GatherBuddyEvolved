namespace GatherBuddy.Gui;

public partial class Interface
{
    internal void ToggleGatherables()
    {
        if (!IsMinimized && CloseGatherables())
        {
            return;
        }

        Open(ItemsPageId);
    }

    internal bool CloseGatherables()
    {
        if (!IsOpen || CurrentPage?.Id != ItemsPageId)
        {
            return false;
        }

        IsOpen = false;
        return true;
    }
}
