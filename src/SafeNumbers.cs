using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanPilot;

/// <summary>JSON can't hold NaN or infinity, and one of them used to make every screen update fail (a blank
/// window and "--" in the tray). They're sent as null instead, which the window shows as a missing value.</summary>
public sealed class SafeFloat : JsonConverter<float>
{
    public override float Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.GetSingle();
    public override void Write(Utf8JsonWriter w, float v, JsonSerializerOptions o)
    { if (float.IsFinite(v)) w.WriteNumberValue(v); else w.WriteNullValue(); }
}

public sealed class SafeDouble : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.GetDouble();
    public override void Write(Utf8JsonWriter w, double v, JsonSerializerOptions o)
    { if (double.IsFinite(v)) w.WriteNumberValue(v); else w.WriteNullValue(); }
}
