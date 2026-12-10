using UnitsNet;

namespace EpsilonCore.Boards;

public record Endstop : ISwitch
{
    /// <summary>
    /// <see cref="Debounce"/> when it isn't set.
    /// </summary>
    public static readonly Duration DefaultDebounce = Duration.FromMilliseconds(1);

    /// <summary>
    /// The longest <see cref="Debounce"/> accepted.
    /// </summary>
    public static readonly Duration MaxDebounce = Duration.FromMilliseconds(100);

    public Endstop(
        string name,
        IPin pin,
        bool isMinEndstop,
        bool inverted,
        bool activated)
    {
        //KinematicSystemId = kinematicSystemId;
        Pin = pin;
        Name = name;
        IsMinEndstop = isMinEndstop;
        Inverted = inverted;
        Activated = activated;
    }

    public IPin Pin { get; init; }

    public bool Inverted { get; init; }

    public bool Activated { get; init; }

    public uint Id { get; init; }

    //public int KinematicSystemId { get; }

    public string Name { get; init; }

    public bool IsMinEndstop { get; init; }

    /// <summary>
    /// How long the endstop must read triggered without a break before homing counts it as triggered, so noise can't
    /// stop homing early (0 to <see cref="MaxDebounce"/>). Its stepper keeps moving for this long after the switch
    /// closes, which is counted, so it only shifts where homing stops. Defaults to <see cref="DefaultDebounce"/>.
    /// </summary>
    public Duration Debounce { get; init; } = DefaultDebounce;

    public string MinOrMaxStr => IsMinEndstop ? "min" : "max";

}
