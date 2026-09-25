using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>One saved version of a brief block.</summary>
    public sealed record BriefBlock(string ProjectId, string Name, int Version, string Content, string CreatedBy, DateTime CreatedUtc);

    /// <summary>
    /// Named, versioned blocks of brief text a PM saves once and references from many spawn_helper jobs as
    /// <c>{{block:name}}</c> (task 744d5641). The motivating case: one ~3 KB "standing rules" block pasted
    /// into eight helper briefs, each copy slightly hand-edited, eating a fifth of the 16,000-char cap.
    ///
    /// <para><b>Append-only.</b> A save never changes a row; it adds the next version. A helper spawned
    /// against version 2 was told version 2, and a later save must not make the record say otherwise.
    /// <c>{{block:name}}</c> means the latest version, <c>{{block:name@2}}</c> a pinned one.</para>
    ///
    /// <para><b>Names are lowercase only</b> (<see cref="NamePattern"/>). That removes the case question
    /// rather than answering it: with no uppercase allowed there is no "Standing-Rules" to be confused with
    /// "standing-rules", so every lookup can be exact.</para>
    ///
    /// <para>Owns its own connection and <see cref="DbGate"/>, like the other small stores, so nothing is
    /// added to TaskDatabase.</para>
    /// </summary>
    public sealed class BriefBlockStore : IDisposable
    {
        /// <summary>Largest block content accepted, in characters: the same size as a whole brief.</summary>
        public const int MaxContentChars = 16_000;

        /// <summary>
        /// The name rule without anchors, shared with <see cref="BriefBlockExpander"/> so the two cannot drift:
        /// lowercase letter or digit first, then lowercase letters, digits, '.', '_', '-'; at most 64.
        /// </summary>
        public const string NameBody = "[a-z0-9][a-z0-9._-]{0,63}";

        /// <summary><see cref="NameBody"/>, anchored.</summary>
        public static readonly Regex NamePattern = new("^" + NameBody + "$", RegexOptions.CultureInvariant);

        private readonly SQLiteConnection _connection;
        private readonly DbGate _gate = new DbGate();

        public BriefBlockStore()
        {
            _connection = MultiterminalDb.Open();
            EnsureSchema();
        }

        public void Dispose()
        {
            _connection?.Close();
            _connection?.Dispose();
            GC.SuppressFinalize(this);
        }

        private void EnsureSchema()
        {
            using var gate = _gate.Enter();
            using var cmd = new SQLiteCommand(@"
                CREATE TABLE IF NOT EXISTS brief_blocks (
                    project_id TEXT NOT NULL,
                    name TEXT NOT NULL,
                    version INTEGER NOT NULL,
                    content TEXT NOT NULL,
                    created_by TEXT,
                    created_at TEXT NOT NULL,
                    PRIMARY KEY (project_id, name, version)
                )", _connection);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Why <paramref name="name"/> is not a valid block name, or null when it is.</summary>
        public static string ValidateName(string name)
        {
            if (string.IsNullOrEmpty(name) || !NamePattern.IsMatch(name))
            {
                return $"'{name}' is not a valid block name: use lowercase letters, digits, '.', '_' and '-', starting with a letter or digit, at most 64 characters.";
            }

            return null;
        }

        /// <summary>
        /// Saves <paramref name="content"/> as the next version of the block. Throws
        /// <see cref="ArgumentException"/> for a blank project, an invalid name, or blank/oversized content.
        /// </summary>
        public BriefBlock Save(string projectId, string name, string content, string createdBy)
        {
            using var gate = _gate.Enter();
            if (string.IsNullOrWhiteSpace(projectId))
                throw new ArgumentException("projectId is required.", nameof(projectId));
            string nameError = ValidateName(name);
            if (nameError != null)
                throw new ArgumentException(nameError, nameof(name));
            if (string.IsNullOrWhiteSpace(content))
                throw new ArgumentException("content is required.", nameof(content));
            if (content.Length > MaxContentChars)
                throw new ArgumentException($"content is {content.Length} chars; a block holds at most {MaxContentChars}.", nameof(content));

            DateTime now = DateTime.UtcNow;

            // One statement computes and inserts the next version, so two concurrent saves cannot both take
            // the same number; the primary key would refuse the second even if they could.
            using var cmd = new SQLiteCommand(@"
                INSERT INTO brief_blocks (project_id, name, version, content, created_by, created_at)
                SELECT @projectId, @name, COALESCE(MAX(version), 0) + 1, @content, @createdBy, @now
                FROM brief_blocks WHERE project_id = @projectId AND name = @name;
                SELECT MAX(version) FROM brief_blocks WHERE project_id = @projectId AND name = @name;", _connection);
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@content", content);
            cmd.Parameters.AddWithValue("@createdBy", (object)createdBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@now", now.ToString("o", CultureInfo.InvariantCulture));

            int version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return new BriefBlock(projectId, name, version, content, createdBy, now);
        }

        /// <summary>
        /// The block's latest version, or the given <paramref name="version"/>; null when there is no such
        /// block or version.
        /// </summary>
        public BriefBlock Get(string projectId, string name, int? version = null)
        {
            using var gate = _gate.Enter();
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrEmpty(name))
                return null;

            // One constant query for both cases: a null @version means "latest".
            using var cmd = new SQLiteCommand(@"
                SELECT project_id, name, version, content, created_by, created_at FROM brief_blocks
                WHERE project_id = @projectId AND name = @name AND (@version IS NULL OR version = @version)
                ORDER BY version DESC LIMIT 1", _connection);
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@version", version.HasValue ? version.Value : DBNull.Value);

            using var reader = cmd.ExecuteReader();
            return reader.Read() ? Read(reader) : null;
        }

        /// <summary>The latest version of every block in the project, by name.</summary>
        public List<BriefBlock> ListLatest(string projectId)
        {
            using var gate = _gate.Enter();
            var list = new List<BriefBlock>();
            if (string.IsNullOrWhiteSpace(projectId))
                return list;

            using var cmd = new SQLiteCommand(@"
                SELECT b.project_id, b.name, b.version, b.content, b.created_by, b.created_at
                FROM brief_blocks b
                JOIN (SELECT name, MAX(version) AS v FROM brief_blocks WHERE project_id = @projectId GROUP BY name) m
                  ON b.name = m.name AND b.version = m.v
                WHERE b.project_id = @projectId
                ORDER BY b.name", _connection);
            cmd.Parameters.AddWithValue("@projectId", projectId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(Read(reader));
            return list;
        }

        private static BriefBlock Read(SQLiteDataReader r)
        {
            DateTime created = DateTime.Parse(r.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            return new BriefBlock(
                r.GetString(0),
                r.GetString(1),
                Convert.ToInt32(r.GetValue(2), CultureInfo.InvariantCulture),
                r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                created);
        }
    }
}
