namespace SandUp.Domain;

public enum LunarEclipseKind { None, Partial, Total }

/// <summary>
/// Astronomical lunar phase, distance, seasonal terminator tilt, and eclipse prediction
/// computed via Meeus lunar orbital series (evaluated at 12:00 UTC).
/// </summary>
public readonly record struct MoonPhase(
    double Phase,
    double AgeDays,
    double Illumination,
    string Name,
    double DistanceKm,
    double TerminatorTiltRad,
    LunarEclipseKind Eclipse)
{
    public const double SynodicMonthDays = 29.530588853;
    private const double MeanDistanceKm = 385000.56;
    private const double DegToRad = Math.PI / 180.0;
    private static readonly DateOnly J2000Date = new(2000, 1, 1);

    public int IlluminationPercent => (int)Math.Round(Illumination * 100, MidpointRounding.AwayFromZero);
    public double RelativeRadius => MeanDistanceKm / DistanceKm;
    public bool IsSupermoon => Name == "满月" && DistanceKm < 362_500;
    public bool IsMicromoon => Name == "满月" && DistanceKm > 404_000;

    public string? SpecialEvent => Eclipse switch
    {
        LunarEclipseKind.Total => "月全食",
        LunarEclipseKind.Partial => "月偏食",
        _ => IsSupermoon ? "超级满月" : IsMicromoon ? "微满月" : null
    };

    public static MoonPhase For(DateOnly date)
    {
        double jd = 2451545.0 + (date.DayNumber - J2000Date.DayNumber);
        double t = (jd - 2451545.0) / 36525.0;
        double t2 = t * t;

        double d = NormalizeDeg(297.8501921 + 445267.1114034 * t - 0.0018819 * t2);
        double m = NormalizeDeg(357.5291092 + 35999.0502909 * t - 0.0001536 * t2);
        double mp = NormalizeDeg(134.9633964 + 477198.8675055 * t + 0.0087414 * t2);
        double f = NormalizeDeg(93.2720950 + 483202.0175233 * t - 0.0036539 * t2);
        double ls = NormalizeDeg(280.46646 + 36000.76983 * t);

        double dRad = d * DegToRad;
        double mRad = m * DegToRad;
        double mpRad = mp * DegToRad;
        double lsRad = ls * DegToRad;

        double elongationDeg = NormalizeDeg(
            d
            + 6.289 * Math.Sin(mpRad)
            - 2.100 * Math.Sin(mRad)
            + 1.274 * Math.Sin(2.0 * dRad - mpRad)
            + 0.658 * Math.Sin(2.0 * dRad)
            + 0.214 * Math.Sin(2.0 * mpRad)
            + 0.110 * Math.Sin(dRad));

        double phase = elongationDeg / 360.0;
        double ageDays = phase * SynodicMonthDays;
        double illumination = 0.5 * (1.0 - Math.Cos(elongationDeg * DegToRad));

        double distanceKm = MeanDistanceKm
            - 20905.355 * Math.Cos(mpRad)
            - 3699.111 * Math.Cos(2.0 * dRad - mpRad)
            - 2955.968 * Math.Cos(2.0 * dRad)
            - 569.925 * Math.Cos(2.0 * mpRad);

        // Seasonal ecliptic inclination shifts the terminator tilt up to +-23.44 deg across the year.
        double tiltRad = 23.439 * Math.Cos(lsRad) * DegToRad;

        var eclipse = LunarEclipseKind.None;
        double fullDiff = elongationDeg - 180.0;
        if (Math.Abs(fullDiff) <= 6.5)
        {
            double fAtFull = f - fullDiff * 1.0852;
            double sinF = Math.Abs(Math.Sin(fAtFull * DegToRad));
            if (sinF < 0.088) eclipse = LunarEclipseKind.Total;
            else if (sinF < 0.185) eclipse = LunarEclipseKind.Partial;
        }

        var name = phase switch
        {
            < 0.03 or >= 0.97 => "新月",
            < 0.22 => "蛾眉月",
            < 0.28 => "上弦月",
            < 0.47 => "盈凸月",
            < 0.53 => "满月",
            < 0.72 => "亏凸月",
            < 0.78 => "下弦月",
            _ => "残月"
        };

        return new(phase, ageDays, illumination, name, distanceKm, tiltRad, eclipse);
    }

    private static double NormalizeDeg(double angle)
    {
        double result = angle % 360.0;
        return result < 0 ? result + 360.0 : result;
    }
}
