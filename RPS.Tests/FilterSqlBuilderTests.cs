using RPS.Database;
using Xunit;

namespace RPS.Tests
{
    public class FilterSqlBuilderTests
    {
        [Fact]
        public void BuildOrientationClause_LandscapeAndPortrait_ProduceExpectedSql()
        {
            string landscape = FilterSqlBuilder.BuildOrientationClause("landscape");
            string portrait = FilterSqlBuilder.BuildOrientationClause("portrait");
            string matchPortraitMonitor = FilterSqlBuilder.BuildOrientationClause("match_monitor", monitorWidth: 1080, monitorHeight: 1920);

            Assert.Contains(">", landscape);
            Assert.Contains("display_width", landscape);
            Assert.Contains("display_height", portrait);
            Assert.Equal(portrait, matchPortraitMonitor);
        }

        [Fact]
        public void CombineWhereClauses_CombinesOrientationAndCustomFilter()
        {
            string orient = FilterSqlBuilder.BuildOrientationClause("landscape");
            string combined = FilterSqlBuilder.CombineWhereClauses(orient, true, "media_type = 'image'");

            Assert.Contains("AND", combined);
            Assert.Contains("media_type = 'image'", combined);
        }
    }
}
