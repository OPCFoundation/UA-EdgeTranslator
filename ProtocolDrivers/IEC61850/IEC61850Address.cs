namespace Opc.Ua.Edge.Translator.ProtocolDrivers
{
    using IEC61850.Common;
    using System;

    /// <summary>
    /// The address of a data attribute in a WoT form href: an IEC 61850 object reference plus its
    /// functional constraint, e.g. "simpleIOGenericIO/GGIO1.AnIn1.mag.f?fc=MX" or "simpleIOGenericIO/GGIO1.AnIn1.mag.f[MX]".
    /// Without a functional constraint, SP (setpoint) is used.
    /// </summary>
    public readonly record struct IEC61850Address(string ObjectReference, FunctionalConstraint FunctionalConstraint)
    {
        public const FunctionalConstraint DefaultFunctionalConstraint = FunctionalConstraint.SP;

        /// <summary>Formats the address as a form href, e.g. "LD/LN.DO.DA?fc=MX".</summary>
        public string ToHref() => ObjectReference + "?fc=" + FunctionalConstraint;

        public override string ToString() => ToHref();

        public static IEC61850Address Parse(string href)
        {
            if (!TryParse(href, out IEC61850Address address))
            {
                throw new ArgumentException(
                    $"Expected an IEC 61850 address in the format <LD>/<LN>.<DO>.<DA>?fc=<FC>, e.g. 'myLD/GGIO1.AnIn1.mag.f?fc=MX', not '{href}'.",
                    nameof(href));
            }

            return address;
        }

        public static bool TryParse(string href, out IEC61850Address address)
        {
            address = default;

            if (string.IsNullOrWhiteSpace(href))
            {
                return false;
            }

            string reference = href.Trim();
            string fcText = null;

            int query = reference.IndexOf('?', StringComparison.Ordinal);
            if (query >= 0)
            {
                foreach (string parameter in reference[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] pair = parameter.Split('=', 2);
                    if (pair.Length == 2 && string.Equals(pair[0].Trim(), "fc", StringComparison.OrdinalIgnoreCase))
                    {
                        fcText = pair[1].Trim();
                    }
                }

                reference = reference[..query];
            }

            int bracket = reference.IndexOf('[', StringComparison.Ordinal);
            if (bracket >= 0)
            {
                if (!reference.EndsWith(']') || fcText != null)
                {
                    return false;
                }

                fcText = reference[(bracket + 1)..^1];
                reference = reference[..bracket];
            }

            reference = reference.Trim();
            if (reference.Length == 0 || reference.Contains(' ', StringComparison.Ordinal))
            {
                return false;
            }

            FunctionalConstraint fc = DefaultFunctionalConstraint;
            if (fcText != null && !TryParseFunctionalConstraint(fcText, out fc))
            {
                return false;
            }

            address = new IEC61850Address(reference, fc);
            return true;
        }

        private static bool TryParseFunctionalConstraint(string text, out FunctionalConstraint fc)
        {
            fc = FunctionalConstraint.NONE;

            // only the two-letter names, not numbers or the ALL/NONE wildcards
            if (text.Length != 2
                || !char.IsAsciiLetter(text[0])
                || !char.IsAsciiLetter(text[1])
                || !Enum.TryParse(text, ignoreCase: true, out fc))
            {
                return false;
            }

            return true;
        }
    }
}
