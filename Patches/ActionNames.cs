using System;
using System.Text;

namespace PapersPleaseIntegration.Patches
{
    /// <summary>
    /// Converts player-facing action labels to the Neuro API's unique action
    /// identifier format: lowercase letters/digits with underscore or dash
    /// separators.
    /// </summary>
    internal static class ActionNames
    {
        internal static string Normalize(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            var result = new StringBuilder(name.Length);
            bool separator = false;
            foreach (char c in name.Trim().ToLowerInvariant())
            {
                bool allowed = (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!allowed)
                {
                    separator = true;
                    continue;
                }

                if (separator && result.Length > 0 &&
                    result[result.Length - 1] != '_' &&
                    result[result.Length - 1] != '-')
                    result.Append('_');
                separator = false;
                result.Append(c);
            }

            return result.ToString().Trim('_');
        }
    }
}
