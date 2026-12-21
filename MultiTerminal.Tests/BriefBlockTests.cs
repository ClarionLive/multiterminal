using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// <see cref="BriefBlockStore"/> on a real temp SQLite DB, and <see cref="BriefBlockExpander"/> against it
    /// (task 744d5641).
    /// </summary>
    public sealed class BriefBlockTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly BriefBlockStore _store;

        public BriefBlockTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_briefblocks_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            _store = new BriefBlockStore();
        }

        public void Dispose()
        {
            _store.Dispose();
            SQLiteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                try { File.Delete(_dbPath + suffix); }
                catch (IOException) { }
            }

            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
        }

        [Fact]
        public void Each_save_is_a_new_version_and_old_versions_keep_their_text()
        {
            var v1 = _store.Save("p1", "standing-rules", "rules v1", "Diana");
            var v2 = _store.Save("p1", "standing-rules", "rules v2", "Diana");

            Assert.Equal(1, v1.Version);
            Assert.Equal(2, v2.Version);
            Assert.Equal("rules v2", _store.Get("p1", "standing-rules").Content);
            Assert.Equal("rules v1", _store.Get("p1", "standing-rules", 1).Content);
            Assert.Null(_store.Get("p1", "standing-rules", 3));
        }

        [Fact]
        public void Blocks_are_per_project()
        {
            _store.Save("p1", "rules", "project one", "A");
            _store.Save("p2", "rules", "project two", "B");

            Assert.Equal("project one", _store.Get("p1", "rules").Content);
            Assert.Equal(1, _store.Get("p2", "rules").Version);
            Assert.Null(_store.Get("p3", "rules"));
        }

        [Fact]
        public void ListLatest_returns_one_row_per_name_at_its_newest_version()
        {
            _store.Save("p1", "b", "b1", "A");
            _store.Save("p1", "a", "a1", "A");
            _store.Save("p1", "b", "b2", "A");
            _store.Save("p2", "c", "other project", "A");

            var list = _store.ListLatest("p1");

            Assert.Equal(new[] { "a", "b" }, list.ConvertAll(b => b.Name));
            Assert.Equal("b2", list[1].Content);
            Assert.Equal(2, list[1].Version);
        }

        [Theory]
        [InlineData("Standing-Rules")]
        [InlineData("-rules")]
        [InlineData("has space")]
        [InlineData("a/b")]
        [InlineData("")]
        public void Invalid_names_are_refused(string name)
        {
            Assert.Throws<ArgumentException>(() => _store.Save("p1", name, "x", "A"));
        }

        [Fact]
        public void Oversized_content_is_refused_and_the_cap_itself_is_accepted()
        {
            Assert.Throws<ArgumentException>(() => _store.Save("p1", "big", new string('x', BriefBlockStore.MaxContentChars + 1), "A"));
            Assert.Equal(1, _store.Save("p1", "big", new string('x', BriefBlockStore.MaxContentChars), "A").Version);
        }

        [Fact]
        public void Expand_replaces_latest_and_pinned_references_and_reports_versions()
        {
            _store.Save("p1", "rules", "OLD", "A");
            _store.Save("p1", "rules", "NEW", "A");

            var r = BriefBlockExpander.Expand("a {{block:rules}} b {{block:rules@1}} c {{block:rules}}", (n, v) => _store.Get("p1", n, v));

            Assert.True(r.Success);
            Assert.Equal("a NEW b OLD c NEW", r.Text);
            // v2 came in through {{block:rules}} (latest), v1 only through {{block:rules@1}} (pinned).
            Assert.Equal(new[] { new BriefBlockUse("rules", 2, Pinned: false, CreatedBy: "A"), new BriefBlockUse("rules", 1, Pinned: true, CreatedBy: "A") }, r.Used);
        }

        [Fact]
        public void Expand_reports_every_missing_reference_and_changes_nothing()
        {
            _store.Save("p1", "rules", "R", "A");
            const string job = "{{block:rules}} {{block:nope}} {{block:rules@9}}";

            var r = BriefBlockExpander.Expand(job, (n, v) => _store.Get("p1", n, v));

            Assert.False(r.Success);
            Assert.Equal(new[] { "nope", "rules@9" }, r.Missing);
            Assert.Equal(job, r.Text);
        }

        [Fact]
        public void Expand_is_one_pass_so_a_block_that_mentions_a_block_is_not_expanded_again()
        {
            _store.Save("p1", "outer", "see {{block:inner}}", "A");
            _store.Save("p1", "inner", "INNER", "A");

            var r = BriefBlockExpander.Expand("{{block:outer}}", (n, v) => _store.Get("p1", n, v));

            Assert.Equal("see {{block:inner}}", r.Text);
            Assert.Single(r.Used);
        }

        [Theory]
        [InlineData("{{block:Rules}}")]
        [InlineData("{{ block:rules }}")]
        [InlineData("{{block:rules@0}}")]
        [InlineData("{block:rules}")]
        public void Malformed_references_are_left_alone_and_not_looked_up(string text)
        {
            var looked = new List<string>();

            var r = BriefBlockExpander.Expand(text, (n, v) =>
            {
                looked.Add(n);
                return null;
            });

            Assert.True(r.Success);
            Assert.Equal(text, r.Text);
            Assert.Empty(looked);
        }
    }
}
