using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Ticket 6294c8d9: the Max helpers at once rules (Services/MaxHelpersSetting) and the global setting's
    /// store (SettingsService.Get/SetMaxHelpersAtOnce): default 4, range 1..32, and the New Project rule that
    /// a value equal to the global one is not stored on the project.
    /// </summary>
    public sealed class MaxHelpersSettingTests : System.IDisposable
    {
        private readonly string _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mt_maxhelpers_" + System.Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { System.IO.Directory.Delete(_dir, true); } catch (System.IO.IOException) { }
            System.GC.SuppressFinalize(this);
        }

        [Fact]
        public void Settings_with_nothing_stored_reads_4()
        {
            Assert.Equal(4, new SettingsService(_dir).GetMaxHelpersAtOnce());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(9)]
        [InlineData(32)]
        public void Settings_value_in_range_round_trips(int value)
        {
            new SettingsService(_dir).SetMaxHelpersAtOnce(value);
            Assert.Equal(value, new SettingsService(_dir).GetMaxHelpersAtOnce());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(33)]
        [InlineData(-5)]
        public void Settings_value_out_of_range_reads_as_the_default(int value)
        {
            var settings = new SettingsService(_dir);
            settings.SetMaxHelpersAtOnce(9);
            settings.SetMaxHelpersAtOnce(value);
            Assert.Equal(4, new SettingsService(_dir).GetMaxHelpersAtOnce());
        }

        [Theory]
        [InlineData(null, 4)]
        [InlineData("", 4)]
        [InlineData("abc", 4)]
        [InlineData("0", 4)]
        [InlineData("33", 4)]
        [InlineData(" 12 ", 12)]
        public void A_stored_global_text_reads_as_itself_only_when_valid(string stored, int expected)
        {
            Assert.Equal(expected, MaxHelpersSetting.ReadGlobal(stored));
        }

        [Fact]
        public void New_project_with_the_prefilled_global_value_stays_null()
        {
            Assert.Null(MaxHelpersSetting.ForNewProject(chosen: 4, global: 4));
            Assert.Null(MaxHelpersSetting.ForNewProject(chosen: 9, global: 9));
        }

        [Fact]
        public void New_project_with_a_different_value_stores_it()
        {
            Assert.Equal(2, MaxHelpersSetting.ForNewProject(chosen: 2, global: 4));
            Assert.Equal(4, MaxHelpersSetting.ForNewProject(chosen: 4, global: 6));
        }

        [Fact]
        public void New_project_with_an_out_of_range_value_stores_nothing()
        {
            Assert.Null(MaxHelpersSetting.ForNewProject(chosen: 0, global: 4));
            Assert.Null(MaxHelpersSetting.ForNewProject(chosen: 40, global: 4));
        }

        [Theory]
        [InlineData(null, 4, 4)]
        [InlineData(2, 4, 2)]
        [InlineData(0, 6, 6)]
        [InlineData(null, 99, 4)]
        public void Effective_limit_is_the_valid_project_value_else_the_global(int? project, int global, int expected)
        {
            Assert.Equal(expected, MaxHelpersSetting.Effective(project, global));
        }
    }
}
