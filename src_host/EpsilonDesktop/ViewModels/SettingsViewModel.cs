using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonDesktop.Models;
using GenericHelpers;

namespace EpsilonDesktop.ViewModels;

public partial class SettingsViewModel(AppSettings settings) : ObservableObject
{
    [ObservableProperty]
    public partial AppSettings Settings { get; set; } = settings;

    [RelayCommand]
    public void Save()
    {
        Result result = Settings.Save();
        if (result.IsError)
        {
            Helpers.DisplayErrorMessage($"Failed to save settings:\n{Constants.SETTINGS_FILE_PATH}\n{result.Exception.Message}", "Save Error");
            return;
        }
    }
}