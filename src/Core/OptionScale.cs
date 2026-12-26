using System.Globalization;

namespace ModDeck;

// Halfling slides between integer positions. Translate only at the boundary so
// dragging and entering a decimal use exactly the same step and stored value.
internal sealed class OptionScale
{
    private const int MaxIndex = 1 << 24;
    private readonly OptionSpec spec;
    internal int Last { get; }

    private OptionScale(OptionSpec spec, int last) => (this.spec, Last) = (spec, last);

    internal static OptionScale? Create(OptionSpec spec)
    {
        if (spec.Kind == "choice")
            return spec.Choices.Length is > 0 and <= MaxIndex + 1 ? new(spec, spec.Choices.Length - 1) : null;
        if (spec.Kind != "number" || spec.Step <= 0 || spec.Max < spec.Min) return null;
        try
        {
            // Verify all positions fit in decimal at the precision of the step.
            // Very large ranges keep the direct editor and never allocate a tick array.
            decimal factor = 1;
            int places = Math.Max(spec.Min.Scale, Math.Max(spec.Max.Scale, spec.Step.Scale));
            for (int i = 0; i < places; i++) factor *= 10;
            decimal span = spec.Max * factor - spec.Min * factor;
            decimal step = spec.Step * factor;
            decimal last = (span - span % step) / step;
            return last <= MaxIndex ? new(spec, (int)last) : null;
        }
        catch (OverflowException) { return null; }
    }

    internal int Index(string value)
    {
        if (spec.Kind == "choice")
            return Array.IndexOf(spec.Choices, Options.Validate(spec, value));
        return (int)((Options.ValidateNumber(spec, value) - spec.Min) / spec.Step);
    }

    internal string ValueAt(int index)
    {
        index = Math.Clamp(index, 0, Last);
        return spec.Kind == "choice" ? spec.Choices[index] : Options.Format(spec.Min + index * spec.Step);
    }

    internal static int Position(float x, float width, float thumb, int last) => width <= thumb || last <= 0 ? 0
        : (int)MathF.Round(Math.Clamp((x - thumb / 2) / (width - thumb), 0f, 1f) * last, MidpointRounding.AwayFromZero);
}
