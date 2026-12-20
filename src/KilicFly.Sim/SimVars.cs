using System.Runtime.InteropServices;
using Microsoft.FlightSimulator.SimConnect;

namespace KilicFly.Sim;

/// <summary>
/// The data definition sent to SimConnect. Field order in <see cref="SimVarsStruct"/> MUST match
/// the order of <see cref="Definitions"/>: SimConnect fills the struct as raw bytes in that order.
/// </summary>
internal static class SimVars
{
    public static readonly (string Name, string Unit, SIMCONNECT_DATATYPE Type)[] Definitions =
    [
        ("TITLE", "", SIMCONNECT_DATATYPE.STRING256),
        ("PLANE LATITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE LONGITUDE", "degrees", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE ALT ABOVE GROUND", "feet", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE HEADING DEGREES TRUE", "degrees", SIMCONNECT_DATATYPE.FLOAT64),
        ("GROUND VELOCITY", "knots", SIMCONNECT_DATATYPE.FLOAT64),
        ("AIRSPEED INDICATED", "knots", SIMCONNECT_DATATYPE.FLOAT64),
        ("VERTICAL SPEED", "feet per minute", SIMCONNECT_DATATYPE.FLOAT64),
        ("SIM ON GROUND", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("FUEL TOTAL QUANTITY WEIGHT", "pounds", SIMCONNECT_DATATYPE.FLOAT64),
        ("TOTAL WEIGHT", "pounds", SIMCONNECT_DATATYPE.FLOAT64),
        ("EMPTY WEIGHT", "pounds", SIMCONNECT_DATATYPE.FLOAT64),
        ("BRAKE PARKING POSITION", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("ELECTRICAL MASTER BATTERY", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("GENERAL ENG COMBUSTION:1", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("GENERAL ENG COMBUSTION:2", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("GENERAL ENG COMBUSTION:3", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("GENERAL ENG COMBUSTION:4", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("G FORCE", "gforce", SIMCONNECT_DATATYPE.FLOAT64),
        ("OVERSPEED WARNING", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("STALL WARNING", "bool", SIMCONNECT_DATATYPE.FLOAT64),
        ("SIMULATION RATE", "number", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE TOUCHDOWN NORMAL VELOCITY", "feet per second", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE PITCH DEGREES", "degrees", SIMCONNECT_DATATYPE.FLOAT64),
        ("PLANE BANK DEGREES", "degrees", SIMCONNECT_DATATYPE.FLOAT64),
    ];
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
internal struct SimVarsStruct
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
    public string Title;
    public double Latitude;
    public double Longitude;
    public double AltitudeFt;
    public double AltAglFt;
    public double HeadingTrue;
    public double GroundSpeedKts;
    public double IasKts;
    public double VerticalSpeedFpm;
    public double OnGround;
    public double FuelLbs;
    public double TotalWeightLbs;
    public double EmptyWeightLbs;
    public double ParkingBrake;
    public double BatteryMaster;
    public double Eng1;
    public double Eng2;
    public double Eng3;
    public double Eng4;
    public double GForce;
    public double Overspeed;
    public double Stall;
    public double SimRate;
    public double TouchdownNormalVelocityFps;
    public double PitchDeg;
    public double BankDeg;
}
