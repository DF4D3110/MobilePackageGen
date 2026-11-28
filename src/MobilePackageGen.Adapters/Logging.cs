/*
 * Copyright (c) The LumiaWOA and DuoWOA authors
 * 
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 * 
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */
namespace MobilePackageGen
{
    public static class Logging
    {
        private static readonly object lockObj = new();

        private static readonly ConsoleColor originalConsoleColor;

        private static readonly bool _hasConsole;

        private static string? _logFile;

        public static bool HasConsole => _hasConsole;

        /// <summary>Route a copy of all log output to a file (e.g. the build output directory).</summary>
        public static void SetLogFile(string? path)
        {
            lock (lockObj)
            {
                _logFile = path;
                if (!string.IsNullOrEmpty(path))
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, $"Log started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n");
                }
            }
        }

        /// <summary>Full path of the current log file, or null when none is set.</summary>
        public static string? LogFilePath => _logFile;

        /// <summary>
        /// Whether in-place progress bar updates (Log(..., returnLine: false)) are written to the log file.
        /// Off by default: those lines repeat once per file and are useless outside a live console,
        /// they only bloat build.log.
        /// </summary>
        public static bool LogProgressBarsToFile { get; set; } = false;
        /// <summary>
        /// When true, per-file progress lines ("Adding file N of M") are emitted (interactive use).
        /// Batch runs leave this off so logs stay small.
        /// </summary>
        public static bool LogPerFileProgress { get; set; } = false;

        static Logging()
        {
            try
            {
                originalConsoleColor = Console.ForegroundColor;
                _ = Console.WindowHeight;
                _hasConsole = true;
            }
            catch
            {
                _hasConsole = false;
                originalConsoleColor = ConsoleColor.Gray;
            }
        }

        public static void ShowProgress(long CurrentProgress,
                                        long TotalProgress,
                                        DateTime startTime,
                                        bool DisplayRed)
        {
            uint ProgressPercentage = TotalProgress == 0 ? 100 : (uint)(CurrentProgress * 100 / TotalProgress);

            DateTime now = DateTime.Now;
            TimeSpan timeSoFar = now - startTime;

            TimeSpan remaining = new(0);

            double milliSecondsRemaining;
            if ((TotalProgress - CurrentProgress) == 0)
            {
                milliSecondsRemaining = 0;
            }
            else
            {
                milliSecondsRemaining = (double)(timeSoFar.TotalMilliseconds / CurrentProgress * (TotalProgress - CurrentProgress));
            }

            try
            {
                remaining = TimeSpan.FromMilliseconds(milliSecondsRemaining);
            }
            catch { }

            LoggingLevel level;

            if (DisplayRed)
            {
                level = LoggingLevel.Warning;
            }
            else
            {
                level = LoggingLevel.Information;
            }

            Log($"{GetDISMLikeProgressBar(ProgressPercentage)} {remaining:hh\\:mm\\:ss\\.f}", severity: level, returnLine: false);
        }

        public static string GetDISMLikeProgressBar(double percentage)
        {
            if (double.IsNaN(percentage) || double.IsInfinity(percentage) || percentage < 0)
            {
                percentage = 0;
            }
            else if (percentage > 100)
            {
                percentage = 100;
            }

            int eqsLength = (int)Math.Floor(percentage * 55.0 / 100.0);
            eqsLength = Math.Max(0, Math.Min(55, eqsLength));

            int spacesLength = 55 - eqsLength;
            if (spacesLength < 0) spacesLength = 0;

            string bases = $"{new string('=', eqsLength)}{new string(' ', spacesLength)}";

            bases = bases.Insert(28, $"{percentage:0.00}%");

            if (percentage == 100)
            {
                bases = bases[1..];
            }
            else if (percentage < 10)
            {
                bases = bases.Insert(28, " ");
            }

            return $"[{bases}]";
        }

        public static void Log(string message = "", LoggingLevel severity = LoggingLevel.Information, bool returnLine = true)
        {
            lock (lockObj)
            {
                if (message?.Length == 0)
                {
                    Console.WriteLine();
                    return;
                }

                string msg = "";

                switch (severity)
                {
                    case LoggingLevel.Warning:
                        msg = "  Warning  ";
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        break;
                    case LoggingLevel.Error:
                        msg = "   Error   ";
                        Console.ForegroundColor = ConsoleColor.Red;
                        break;
                    case LoggingLevel.Information:
                        msg = "Information";
                        Console.ForegroundColor = originalConsoleColor;
                        break;
                }

                bool returnToLineDueToMessage = false;

                if (message?.StartsWith('\r') == true)
                {
                    message = message[1..];
                    returnToLineDueToMessage = true;
                }

                DateTime dateTime = DateTime.Now;

                message = message.Replace("\n", $"\n{dateTime:'['HH':'mm':'ss']'} ");

                if (returnLine)
                {
                    if (returnToLineDueToMessage)
                    {
                        Console.WriteLine($"\r{dateTime:'['HH':'mm':'ss']'}[{msg}] {message}");
                    }
                    else if (!_hasConsole)
                    {
                        Console.WriteLine($"{dateTime:'['HH':'mm':'ss']'}[{msg}] {message}");
                    }
                    else
                    {
                        int leftPos = Console.GetCursorPosition().Left;

                        if (leftPos != 0)
                        {
                            Console.WriteLine();
                        }

                        Console.WriteLine($"{dateTime:'['HH':'mm':'ss']'}[{msg}] {message}");

                        if (leftPos != 0)
                        {
                            Console.WriteLine(new string(' ', leftPos));
                        }
                    }
                }
                else
                {
                    Console.Write($"\r{dateTime:'['HH':'mm':'ss']'}[{msg}] {message}");
                }

                if (_hasConsole)
                {
                    Console.ForegroundColor = originalConsoleColor;
                }

                if (!string.IsNullOrEmpty(_logFile) && (returnLine || LogProgressBarsToFile))
                {
                    try
                    {
                        string line = $"{dateTime:'['HH':'mm':'ss']'}[{msg}] {message}\n";
                        File.AppendAllText(_logFile, line);
                    }
                    catch
                    {
                        // Logging must never break the build pipeline.
                    }
                }
            }
        }
    }
}