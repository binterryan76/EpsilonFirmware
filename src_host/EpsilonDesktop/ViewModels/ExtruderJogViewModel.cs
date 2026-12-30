using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Extrusion;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One extruder's row in the extruder half of <see cref="Views.JogAxesControl"/>: its name and whether its retract and
/// extrude buttons can be used.
/// </summary>
/// <param name="extruder">The extruder.</param>
/// <param name="buttonsEnabled">True if its buttons can be used.</param>
public partial class ExtruderJogViewModel(Extruder extruder, bool buttonsEnabled) : ObservableObject
{
    /// <summary>
    /// The extruder; its <see cref="Extruder.AxisId"/> is the filament axis the buttons move.
    /// </summary>
    public Extruder Extruder { get; } = extruder;

    /// <summary>
    /// The extruder's name, such as "Hotend".
    /// </summary>
    public string Name => Extruder.Name;

    /// <summary>
    /// True if its retract and extrude buttons can be used.
    /// </summary>
    [ObservableProperty]
    public partial bool ButtonsEnabled { get; set; } = buttonsEnabled;
}
