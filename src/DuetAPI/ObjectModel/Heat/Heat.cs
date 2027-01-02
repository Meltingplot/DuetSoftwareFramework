using System;
using System.Collections.ObjectModel;

namespace DuetAPI.ObjectModel;

/// <summary>
/// Information about the heat subsystem
/// </summary>
public partial class Heat : ModelObject, IStaticModelObject
{
    /// <summary>
    /// List of configured bed heaters (indices)
    /// </summary>
    /// <seealso cref="Heater"/>
    /// <remarks>
    /// Items may be -1 if unconfigured
    /// </remarks>
    [Obsolete("use bedHeaterMapping instead")]
    public ObservableCollection<int> BedHeaters { get; } = [];

    /// <summary>
    /// List of configured bed heaters (indices), grouped by bed (first dimension)
    /// </summary>
    /// <remarks>
    /// Items may be -1 if unconfigured
    /// </remarks>
    public ObservableCollection<int[]> BedHeaterMapping { get; } = [];

    /// <summary>
    /// List of configured chamber heaters (indices)
    /// </summary>
    /// <seealso cref="Heater"/>
    /// <remarks>
    /// Items may be -1 if unconfigured
    /// </remarks>
    [Obsolete("use chamberHeaterMapping instead")]
    public ObservableCollection<int> ChamberHeaters { get; } = [];
    
    /// <summary>
    /// List of configured chamber heaters (indices), grouped by chamber (first dimension)
    /// </summary>
    /// <remarks>
    /// Items may be -1 if unconfigured
    /// </remarks>
    public ObservableCollection<int[]> ChamberHeaterMapping { get; } = [];
    
    /// <summary>
    /// Minimum required temperature for extrusion moves (in C)
    /// </summary>
    public float ColdExtrudeTemperature
    {
        get => _coldExtrudeTemperature;
        set => SetPropertyValue(ref _coldExtrudeTemperature, value);
    }
    private float _coldExtrudeTemperature = 160F;
    
    /// <summary>
    /// Minimum required temperature for retraction moves (in C)
    /// </summary>
    public float ColdRetractTemperature
    {
        get => _coldRetractTemperature;
        set => SetPropertyValue(ref _coldRetractTemperature, value);
    }
    private float _coldRetractTemperature = 90F;
    
    /// <summary>
    /// List of configured heaters
    /// </summary>
    /// <seealso cref="Heater"/>
    [Live]
    public StaticModelCollection<Heater?> Heaters { get; } = [];

    /// <summary>
    /// Mains frequency by the ripple of the supply voltage (in Hz) or null if the firmware does not follow the mains
    /// </summary>
    [Live]
    public float? MainsFrequency
    {
        get => _mainsFrequency;
        set => SetPropertyValue(ref _mainsFrequency, value);
    }
    private float? _mainsFrequency;

    /// <summary>
    /// Time from the highest supply voltage to the start of the power of the mains heaters, as seen on the supply voltage (in ms),
    /// or null if the firmware does not measure it
    /// </summary>
    [Live]
    public float? MainsOffset
    {
        get => _mainsOffset;
        set => SetPropertyValue(ref _mainsOffset, value);
    }
    private float? _mainsOffset;
}
