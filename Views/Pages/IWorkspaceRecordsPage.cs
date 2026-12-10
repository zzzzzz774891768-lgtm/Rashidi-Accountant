using System.Windows.Controls;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    /// <summary>Implemented by each independent workspace page that owns its own records grid.</summary>
    public interface IWorkspaceRecordsPage
    {
        DataGrid RecordsGrid { get; }
    }
}
