namespace OCPPCentralSystem
{
    using System;
    using System.Globalization;

    /// <summary>
    /// Reads the string inputs of a central system command, which follow the charge point ID.
    /// </summary>
    internal static class OCPPArguments
    {
        public static string Optional(string[] arguments, int index)
        {
            if ((arguments == null) || (index >= arguments.Length) || string.IsNullOrWhiteSpace(arguments[index]))
            {
                return null;
            }

            return arguments[index].Trim();
        }

        public static string Required(string[] arguments, int index, string action, string name)
        {
            return Optional(arguments, index) ?? throw new ArgumentException($"{action} requires the input {name}.");
        }

        public static int RequiredInt(string[] arguments, int index, string action, string name)
        {
            string value = Required(arguments, index, action, name);
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            {
                throw new ArgumentException($"The input {name} of {action} must be an integer, not '{value}'.");
            }

            return result;
        }

        public static int? OptionalInt(string[] arguments, int index, string action, string name)
        {
            return (Optional(arguments, index) == null) ? null : RequiredInt(arguments, index, action, name);
        }

        public static decimal RequiredDecimal(string[] arguments, int index, string action, string name)
        {
            string value = Required(arguments, index, action, name);
            if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal result))
            {
                throw new ArgumentException($"The input {name} of {action} must be a number, not '{value}'.");
            }

            return result;
        }

        /// <summary>
        /// Returns the allowed value that matches the input regardless of case.
        /// </summary>
        public static string OneOf(string value, string action, string name, params string[] allowed)
        {
            foreach (string candidate in allowed)
            {
                if (string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            throw new ArgumentException($"The input {name} of {action} must be one of {string.Join(", ", allowed)}, not '{value}'.");
        }
    }
}
