using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Ticket 053f575d: MainForm.DecideLaunchClaudeModel needs a live form, so a source check pins that it reads the
    /// project's three model fields and passes each one, in order, to ClaudeModelLaunchPolicy.Decide. It scans that
    /// one method with comment lines removed, and does not check what each launch site does with the result.
    /// </summary>
    public class ProjectModelLaunchWiringTests
    {
        private static string MethodBody([CallerFilePath] string here = null)
        {
            string path = Path.Combine(Path.GetDirectoryName(here), "..", "MainForm.cs");
            string src = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            int start = src.IndexOf("private ClaudeModelDecision DecideLaunchClaudeModel(", StringComparison.Ordinal);
            Assert.True(start >= 0, "DecideLaunchClaudeModel not found");
            int end = src.IndexOf("\n        }\n", start, StringComparison.Ordinal);
            Assert.True(end > start, "end of DecideLaunchClaudeModel not found");
            string body = string.Join("\n", src.Substring(start, end - start).Split('\n')
                .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            Assert.True(body.Length > 800, $"extraction looks too short ({body.Length})");
            return body;
        }

        [Fact]
        public void The_launch_decision_gets_all_three_project_models()
        {
            string body = MethodBody();
            Assert.Matches(@"projectModel = row\?\.ClaudeModel;", body);
            Assert.Matches(@"projectHelperModel = row\?\.ClaudeHelperModel;", body);
            Assert.Matches(@"projectSubagentModel = row\?\.ClaudeSubagentModel;", body);
            Assert.Matches(
                new Regex(@"ClaudeModelLaunchPolicy\.Decide\(\s*role,\s*requestedModel,\s*projectModel,\s*projectHelperModel,\s*projectSubagentModel,"),
                body);
        }
    }
}
