using CoreDiff = Parley.Core.Diffs.LineDiff;
using Parley.Core.Diffs;
using System.Collections.Generic;

namespace DTech.Parley.Editor.UI
{
    internal static class LineDiff
    {
        public static string[] SplitLines(string text) => CoreDiff.Split(text);

        public static List<DiffLine> Compute(string[] oldLines, string[] newLines)
        {
            var changes = CoreDiff.Compute(oldLines, newLines);
            var result = new List<DiffLine>(changes.Count);
            for (int i = 0; i < changes.Count; i++)
            {
                LineChange line = changes[i];
                DiffOperation operation = line.Kind switch
                {
                    ChangeKind.Added => DiffOperation.Insert,
                    ChangeKind.Removed => DiffOperation.Delete,
                    _ => DiffOperation.Equal,
                };
                result.Add(new DiffLine(operation, line.Text, line.OldNumber, line.NewNumber));
            }

            return result;
        }

        public static List<DiffHunk> Hunks(List<DiffLine> lines, int context = 3)
        {
            var ranges = CoreDiff.Hunks(lines, line => line.Operation != DiffOperation.Equal, context);
            var hunks = new List<DiffHunk>(ranges.Count);
            for (int i = 0; i < ranges.Count; i++)
            {
                var hunk = new DiffHunk();
                hunk.AddRange(lines, ranges[i].Start, ranges[i].End);
                hunks.Add(hunk);
            }

            return hunks;
        }
    }
}