namespace Sesame.Services.Mii;

// Limits follow the record validators of each emulator, including fields
// whose allowed range is smaller than the number of bits on disk.
public sealed record MiiAdjustment(string Section, string Label, int Maximum,
    Func<MiiAppearance, int> Read, Action<MiiAppearance, int> Write, int Minimum = 0)
{
    public static IEnumerable<MiiAdjustment> For(MiiTargetKind kind)
    {
        var wii = kind == MiiTargetKind.Wii;
        yield return new("Body", "Height", 127, a => a.Height, (a, v) => a.Height = v);
        yield return new("Body", "Build", 127, a => a.Build, (a, v) => a.Build = v);
        yield return new("Body", "Makeup", 11, a => a.FaceMakeup, (a, v) => a.FaceMakeup = v);
        if (!wii) yield return new("Body", "Wrinkles", 11, a => a.FaceWrinkle, (a, v) => a.FaceWrinkle = v);
        yield return new("Body", "Nose size", 8, a => a.NoseScale, (a, v) => a.NoseScale = v);
        yield return new("Body", "Nose height", 18, a => a.NosePosition, (a, v) => a.NosePosition = v);
        yield return new("Body", "Mouth size", 8, a => a.MouthScale, (a, v) => a.MouthScale = v);
        yield return new("Body", "Mouth height", 18, a => a.MouthPosition, (a, v) => a.MouthPosition = v);
        if (!wii) yield return new("Body", "Mouth shape", 6, a => a.MouthAspect, (a, v) => a.MouthAspect = v);
        yield return new("Eyes", "Eye size", 7, a => a.EyeScale, (a, v) => a.EyeScale = v);
        yield return new("Eyes", "Eye spacing", 12, a => a.EyeSpacing, (a, v) => a.EyeSpacing = v);
        yield return new("Eyes", "Eye height", 18, a => a.EyePosition, (a, v) => a.EyePosition = v);
        yield return new("Eyes", "Eye rotation", 7, a => a.EyeRotate, (a, v) => a.EyeRotate = v);
        if (!wii) yield return new("Eyes", "Eye shape", 6, a => a.EyeAspect, (a, v) => a.EyeAspect = v);
        yield return new("Eyes", "Brow size", 8, a => a.EyebrowScale, (a, v) => a.EyebrowScale = v);
        yield return new("Eyes", "Brow spacing", 12, a => a.EyebrowSpacing, (a, v) => a.EyebrowSpacing = v);
        yield return new("Eyes", "Brow height", wii ? 18 : 15, a => a.EyebrowPosition, (a, v) => a.EyebrowPosition = v, wii ? 3 : 0);
        yield return new("Eyes", "Brow rotation", 11, a => a.EyebrowRotate, (a, v) => a.EyebrowRotate = v);
        if (!wii) yield return new("Eyes", "Brow shape", 6, a => a.EyebrowAspect, (a, v) => a.EyebrowAspect = v);
        yield return new("Details", "Glasses size", 7, a => a.GlassesScale, (a, v) => a.GlassesScale = v);
        yield return new("Details", "Glasses height", 20, a => a.GlassesPosition, (a, v) => a.GlassesPosition = v);
        yield return new("Details", "Moustache style", wii ? 3 : 5, a => a.MustacheType, (a, v) => a.MustacheType = v);
        yield return new("Details", "Moustache size", 8, a => a.MustacheScale, (a, v) => a.MustacheScale = v);
        yield return new("Details", "Moustache height", 16, a => a.MustachePosition, (a, v) => a.MustachePosition = v);
        yield return new("Details", "Mole size", 8, a => a.MoleScale, (a, v) => a.MoleScale = v);
        yield return new("Details", "Mole horizontal position", 16, a => a.MoleX, (a, v) => a.MoleX = v);
        yield return new("Details", "Mole vertical position", 30, a => a.MoleY, (a, v) => a.MoleY = v);
    }
}
