using System;
using System.Collections.Generic;
using System.Text;

namespace LumiShare.ShellExt
{
    /// <summary>
    /// Pure helpers for building the HuaweiShare.exe command line.
    /// Kept free of COM types so the quoting rules can be unit-tested
    /// from the net8.0 test project by linking this file.
    /// </summary>
    internal static class SendCommandLine
    {
        public const string SendSwitch = "--send";

        /// <summary>
        /// Quote one argument following the CommandLineToArgvW rules:
        /// wrap in quotes when it contains a space, tab or quote, escaping
        /// embedded quotes and doubling backslashes that precede a quote
        /// or the closing quote (matters for folder paths ending in "\").
        /// </summary>
        public static string Quote(string arg)
        {
            if (arg == null)
                return "\"\"";

            var needsQuoting = arg.Length == 0;
            if (!needsQuoting)
            {
                foreach (var c in arg)
                {
                    if (c == ' ' || c == '\t' || c == '"')
                    {
                        needsQuoting = true;
                        break;
                    }
                }
            }

            if (!needsQuoting)
                return arg;

            var sb = new StringBuilder(arg.Length + 2);
            sb.Append('"');
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }

                backslashes = 0;
            }

            // Trailing backslashes sit right before the closing quote and
            // must be doubled so they are not read as escaping it.
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// Build the argument string consumed by HuaweiShare.exe:
        /// --send "path1" "path2" ...
        /// </summary>
        public static string BuildArguments(IEnumerable<string> paths)
        {
            var sb = new StringBuilder(SendSwitch);
            if (paths != null)
            {
                foreach (var path in paths)
                {
                    if (string.IsNullOrEmpty(path))
                        continue;

                    sb.Append(' ');
                    sb.Append(Quote(path));
                }
            }

            return sb.ToString();
        }
    }
}
