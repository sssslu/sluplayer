using System.Windows;
using System.Windows.Controls;

namespace SluPlayer.UI.Views;

/// <summary>Nothing loaded: icon, one line (or the last error), open / download.</summary>
public partial class IdleView : UserControl
{
    private readonly IShell _shell;
    private readonly Action _signIn;

    /// <param name="signIn">Opens the sign-in the failed link needs.</param>
    public IdleView(IShell shell, Action signIn)
    {
        _shell = shell;
        _signIn = signIn;
        InitializeComponent();
    }

    /// <param name="error">The last error, null for none.</param>
    /// <param name="loginSite">Name of the site whose sign-in would help with it, null for none.</param>
    public void Update(string? error, string? loginSite)
    {
        MessageText.Text = error ?? "파일을 끌어다 놓거나 열기";
        LoginButton.Visibility = loginSite != null ? Visibility.Visible : Visibility.Collapsed;
        if (loginSite != null) LoginButton.Content = loginSite + " 로그인";
    }

    private void Login_Click(object sender, RoutedEventArgs e) => _signIn();
    private void Open_Click(object sender, RoutedEventArgs e) => _shell.OpenFilesDialog();
    private void Download_Click(object sender, RoutedEventArgs e) => _shell.ShowDownloads();
}
