using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ConsoleMode.Services.Interfaces;
using Microsoft.Win32;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace ConsoleMode.UI;

public partial class AddGameDialog : Window
{
    private readonly IProcessWatcher _processWatcher;
    private readonly IRtssService _rtssService;

    public AddGameDialog(IProcessWatcher processWatcher, IRtssService rtssService)
    {
        _processWatcher = processWatcher;
        _rtssService = rtssService;
        InitializeComponent();
        LoadRunningApps();
    }

    public string SelectedExeName { get; private set; } = string.Empty;
    public string SelectedDisplayName { get; private set; } = string.Empty;

    private void LoadRunningApps()
    {
        IReadOnlyList<RunningAppInfo> apps = _processWatcher.GetRunningWindowedApps();
        RunningAppsList.ItemsSource = apps;
    }

    private void RefreshAppsButton_Click(object sender, RoutedEventArgs e)
    {
        LoadRunningApps();
    }

    private void BrowseExeButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Game Executable",
            Filter = "Executable files (*.exe)|*.exe",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            string fileName = Path.GetFileName(dialog.FileName);
            ExeNameTextBox.Text = fileName;
            if (string.IsNullOrWhiteSpace(DisplayNameTextBox.Text))
            {
                DisplayNameTextBox.Text = Path.GetFileNameWithoutExtension(fileName);
            }
        }
    }

    private void RunningAppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunningAppsList.SelectedItem is RunningAppInfo app)
        {
            ExeNameTextBox.Text = app.ExeName;
            DisplayNameTextBox.Text = app.WindowTitle;
        }
    }

    private void RunningAppsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RunningAppsList.SelectedItem is RunningAppInfo)
        {
            TryConfirmSelection();
        }
    }

    private void ExeNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ValidateInput(showEmptyError: false);
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        TryConfirmSelection();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TryConfirmSelection()
    {
        if (!ValidateInput(showEmptyError: true))
        {
            return;
        }

        string exeName = Path.GetFileName(ExeNameTextBox.Text.Trim());
        string displayName = string.IsNullOrWhiteSpace(DisplayNameTextBox.Text)
            ? Path.GetFileNameWithoutExtension(exeName)
            : DisplayNameTextBox.Text.Trim();

        SelectedExeName = exeName;
        SelectedDisplayName = displayName;
        DialogResult = true;
        Close();
    }

    private bool ValidateInput(bool showEmptyError)
    {
        string rawExe = ExeNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawExe))
        {
            if (showEmptyError)
            {
                ShowError("Choose a running game or browse for a .exe file.");
            }
            else
            {
                ClearError();
            }

            return false;
        }

        string normalizedExe = Path.GetFileName(rawExe);
        if (!normalizedExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Please select a valid .exe executable name (for example, eldenring.exe).");
            return false;
        }

        if (_rtssService.IsProtectedExecutable(normalizedExe))
        {
            ShowError($"'{normalizedExe}' is protected and cannot be capped by ConsoleMode.");
            return false;
        }

        ClearError();
        return true;
    }

    private void ShowError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorText.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ValidationErrorText.Text = string.Empty;
        ValidationErrorText.Visibility = Visibility.Collapsed;
    }
}
