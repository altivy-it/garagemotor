using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GarageMotor.Api.Infrastructure;

/// <summary>
/// Indicadores decimais do contrato: string invariável com ponto e escala fixa, calculada em decimal.
/// O cliente apresenta em pt-BR; a API nunca publica float/double nem formato localizado.
/// </summary>
public static class DecimalIndicator
{
    public const int MaximumScale = 6;

    public static string Format(decimal value, int scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaximumScale);
        var rounded = decimal.Round(value, scale, MidpointRounding.AwayFromZero);
        if (rounded == decimal.Zero)
        {
            rounded = decimal.Zero;
        }

        return rounded.ToString("F" + scale.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    public static bool TryParse(string? value, out decimal result)
    {
        result = default;
        if (string.IsNullOrEmpty(value) || value.Length > 40 || value[^1] == '.' || value[0] == '.' ||
            value.StartsWith("-.", StringComparison.Ordinal) || value.StartsWith('+'))
        {
            return false;
        }

        return decimal.TryParse(
            value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out result);
    }
}

/// <summary>Serializa decimal como string do contrato, com escala fixa.</summary>
public sealed class DecimalIndicatorJsonConverter(int scale) : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !DecimalIndicator.TryParse(reader.GetString(), out var value))
        {
            throw new JsonException("Indicator must be a decimal string.");
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(DecimalIndicator.Format(value, scale));
    }
}
