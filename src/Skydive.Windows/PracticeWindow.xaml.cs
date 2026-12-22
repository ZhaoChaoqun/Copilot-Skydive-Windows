using System.Windows;

namespace Skydive.Windows;

public partial class PracticeWindow : Window
{
    public PracticeWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 20;
        Top = area.Top + 20;
    }
}
