using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlLinq.SyntaxTree.Expressions;

namespace SqlLinq.TimeSeries.UnitTests
{
    [TestClass]
    public class TimeSeriesTests
    {
        private static readonly int[] Stamps = [3, 0, 3];

        private static List<Sample> GetSamples()
        {
            return
            [
                new Sample { Id = 1, Time = 0.0, DriveSpin = 850, PlasmaPressure = 30.5, FuelMix = 14.7, DriveStage = 0, Quantum = false, Note = "Union Point" },
                new Sample { Id = 2, Time = 0.5, DriveSpin = 2500, PlasmaPressure = 55.0, FuelMix = 14.2, DriveStage = 1, Quantum = false, Note = "Moclus" },
                new Sample { Id = 3, Time = 1.0, DriveSpin = 4800, PlasmaPressure = 85.2, FuelMix = 12.9, DriveStage = 2, Quantum = false, Note = "Xelaya" },
                new Sample { Id = 4, Time = 1.5, DriveSpin = 6200, PlasmaPressure = 98.7, FuelMix = 12.1, DriveStage = 2, Quantum = true, Note = "Krill space" },
                new Sample { Id = 5, Time = 2.0, DriveSpin = 7900, PlasmaPressure = 101.3, FuelMix = 11.8, DriveStage = 3, Quantum = true, Note = null },
                new Sample { Id = 6, Time = 2.5, DriveSpin = 3100, PlasmaPressure = 40.0, FuelMix = null, DriveStage = 3, Quantum = false, Note = "Kaylon" },
                new Sample { Id = 7, Time = 3.0, DriveSpin = 5600, PlasmaPressure = 92.0, FuelMix = 12.5, DriveStage = 4, Quantum = true, Note = "" },
                new Sample { Id = 8, Time = 3.5, DriveSpin = 850, PlasmaPressure = 29.9, FuelMix = 14.7, DriveStage = 0, Quantum = false, Note = "Union Point" },
            ];
        }

        private static IList<IDictionary<string, object>> Run(string nrql)
        {
            return new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)).Evaluate(GetSamples());
        }

        private static object[] Column(IEnumerable<IDictionary<string, object>> rows, string name)
        {
            return rows.Select(r => r[name]).ToArray();
        }

        private static Dictionary<string, object> Row(object measured, object ordered)
        {
            return new Dictionary<string, object> { ["Measured"] = measured, ["Ordered"] = ordered };
        }

        [TestMethod]
        public void StreamedBucketsReadEachTimestampOnceAndKeepEmptyBuckets()
        {
            // Arrange
            var reads = 0;
            var query = new TimeSeriesQuery<int>(
                "SELECT count(*) AS Samples FROM shipslog TIMESERIES 1 second",
                value => { reads++; return TimeSpan.FromSeconds(value); });
            var source = Stamps.Select(v => v);

            // Act
            var result = query.Evaluate(source);

            // Assert
            Assert.AreEqual(3, reads);
            CollectionAssert.AreEqual(new object[] { 1, 0, 0, 2 }, Column(result, "Samples"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(result, "BeginTime"));
        }

        [TestMethod]
        public void CollectionsAreReadInPlaceOncePerPass()
        {
            // Arrange
            var reads = 0;
            using var cancellation = new CancellationTokenSource();
            var query = new TimeSeriesQuery<int>("SELECT count(*) AS Samples FROM shipslog TIMESERIES 1 second", value => { reads++; return TimeSpan.FromSeconds(value); });
            var cancelling = new TimeSeriesQuery<int>("SELECT count(*) FROM shipslog", value => { cancellation.Cancel(); return TimeSpan.FromSeconds(value); });
            var changing = Stamps.ToList();
            var changed = new TimeSeriesQuery<int>("SELECT count(*) FROM shipslog", value => { changing.Add(value); return TimeSpan.FromSeconds(value); });
            var collection = Stamps;

            // Act
            var inPlace = query.Evaluate(collection);
            var collectionReads = reads;
            reads = 0;
            var buffered = query.Evaluate(collection.Select(v => v));

            // Assert
            Assert.AreEqual(9, collectionReads);
            Assert.AreEqual(3, reads);
            CollectionAssert.AreEqual(new object[] { 1, 0, 0, 2 }, Column(inPlace, "Samples"));
            CollectionAssert.AreEqual(Column(buffered, "Samples"), Column(inPlace, "Samples"));
            Assert.ThrowsExactly<OperationCanceledException>(() => cancelling.Evaluate(collection, cancellation.Token));
            Assert.ThrowsExactly<InvalidOperationException>(() => changed.Evaluate(changing));
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog", 3 * 3)]
        [DataRow("SELECT count(*), sum(DriveSpin), max(DriveSpin), min(DriveSpin), average(DriveSpin) FROM shipslog WHERE DriveSpin > 0", 3 * 3)]
        [DataRow("SELECT count(*), sum(DriveSpin) FROM shipslog SINCE 1 COMPARE WITH 1 second ago", 3 * 3)]
        public void AggregatesOfAWindowReadItOnce(string nrql, int reads)
        {
            // Arrange
            var read = 0;
            var samples = GetSamples().Take(3).ToArray();
            var query = new TimeSeriesQuery<Sample>(nrql, s => { read++; return TimeSpan.FromSeconds(s.Time); });

            // Act
            var result = query.Evaluate(samples);

            // Assert
            Assert.AreEqual(reads, read);
            CollectionAssert.AreEqual(Column(new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)).Evaluate(samples.Select(s => s)), "count(*)"), Column(result, "count(*)"));
        }

        [TestMethod]
        public void NrqlFunctionNames()
        {
            // Arrange
            var driveSpin = GetSamples().Select(s => (double)s.DriveSpin).ToList();
            var expectedAverage = driveSpin.Average();
            var expectedStddev = Math.Sqrt(driveSpin.Sum(r => Math.Pow(r - driveSpin.Average(), 2)) / (driveSpin.Count - 1));

            // Act
            var row = Run("SELECT average(DriveSpin) AS A, stddev(DriveSpin) AS S, uniqueCount(DriveStage) AS U FROM shipslog").Single();

            // Assert
            Assert.AreEqual(expectedAverage, row["A"]);
            Assert.AreEqual(expectedStddev, (double)row["S"], 1e-6);
            Assert.AreEqual(5, row["U"]);
        }

        [TestMethod]
        public void CommasAndParenthesesInsideStringsAndBracketsAreText()
        {
            // Act
            var rows = Run("SELECT count(*) AS [Samples, all] FROM shipslog FACET cases(DriveSpin < 3000 AS 'a) Malloy, Gordon', DriveSpin >= 3000 AS 'b) LaMarr') AS [Helm]");

            // Assert
            CollectionAssert.AreEqual(new object[] { "b) LaMarr", "a) Malloy, Gordon" }, Column(rows, "Helm"));
            CollectionAssert.AreEqual(new object[] { 5, 3 }, Column(rows, "Samples, all"));
        }

        [TestMethod]
        public void TimeseriesBucketsByDuration()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog TIMESERIES 1 second");

            // Assert
            CollectionAssert.AreEqual(new object[] { 2500, 6200, 7900, 5600 }, Column(rows, "TopSpin"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4) }, Column(rows, "EndTime"));
        }

        [TestMethod]
        public void TimeseriesBucketsAreExactForLargeAndNegativeTimes()
        {
            // Arrange
            const string nrql = "SELECT count(*) AS N FROM shipslog TIMESERIES 1 second";
            var noon = new DateTime(2419, 6, 1, 12, 0, 0);
            var noonTime = TimeSpan.FromTicks(noon.Ticks);
            var absolute = new TimeSeriesQuery<DateTime>(nrql, time => TimeSpan.FromTicks(time.Ticks));
            var ticks = new TimeSeriesQuery<int>(nrql, value => TimeSpan.FromTicks(value));

            // Act
            var absoluteRows = absolute.Evaluate([noon.AddTicks(-1), noon, noon.AddSeconds(1)]);
            var negativeRows = ticks.Evaluate([-1, 0, (int)TimeSpan.TicksPerSecond - 1]);

            // Assert
            CollectionAssert.AreEqual(new object[] { 2, 1 }, Column(absoluteRows, "N"));
            CollectionAssert.AreEqual(new object[] { noonTime - TimeSpan.FromTicks(1), noonTime + TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1) }, Column(absoluteRows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 2, 1 }, Column(negativeRows, "N"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromTicks(-1), TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1) }, Column(negativeRows, "BeginTime"));
        }

        [TestMethod]
        [DataRow("500 ms", 8)]
        [DataRow("500 milliseconds", 8)]
        [DataRow("1", 4)]
        [DataRow("1.5 s", 3)]
        [DataRow("2 seconds", 2)]
        [DataRow("1 minute", 1)]
        [DataRow("1 h", 1)]
        public void TimeseriesUnits(string duration, int buckets)
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog TIMESERIES " + duration);

            // Assert
            Assert.HasCount(buckets, rows);
        }

        [TestMethod]
        public void BucketCountsAddUp()
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog TIMESERIES 1.5 s");

            // Assert
            Assert.AreEqual(8, rows.Sum(r => (int)r["N"]));
        }

        [TestMethod]
        public void BucketsStartAtTheWindow()
        {
            // Arrange
            var query = new TimeSeriesQuery<int>("SELECT count(*) AS N, rate(count(*), 1 second) AS R FROM shipslog TIMESERIES 3 seconds", value => TimeSpan.FromSeconds(value));
            var since = new TimeSeriesQuery<int>("SELECT count(*) AS N FROM shipslog SINCE 101 TIMESERIES 4 seconds", value => TimeSpan.FromSeconds(value));
            var source = Enumerable.Range(100, 10);

            // Act
            var rows = query.Evaluate(source);
            var sinceRows = since.Evaluate(source);

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(103), TimeSpan.FromSeconds(106), TimeSpan.FromSeconds(109) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 3, 3, 3, 1 }, Column(rows, "N"));
            CollectionAssert.AreEqual(new object[] { 1.0, 1.0, 1.0, 1.0 / 3 }, Column(rows, "R"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(101), TimeSpan.FromSeconds(105), TimeSpan.FromSeconds(109) }, Column(sinceRows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 4, 4, 1 }, Column(sinceRows, "N"));
        }

        [TestMethod]
        [DataRow("SINCE 5 seconds ago COMPARE WITH 5 seconds ago TIMESERIES 2 seconds", "104/2, 106/2, 108/1 | 99/2, 101/2, 103/1")]
        [DataRow("SINCE 4 seconds ago COMPARE WITH 4 seconds ago TIMESERIES 1 second", "105/1, 106/1, 107/1, 108/1 | 101/1, 102/1, 103/1, 104/1")]
        public void CompareWithBucketsLineUpRowForRow(string clauses, string expected)
        {
            // Arrange
            var query = new TimeSeriesQuery<int>("SELECT count(*) AS N FROM shipslog " + clauses, value => TimeSpan.FromSeconds(value));

            // Act
            var rows = query.Evaluate(Enumerable.Range(100, 10));

            // Assert
            Assert.AreEqual(expected, string.Join(" | ", rows.GroupBy(r => r["Comparison"]).Select(g => string.Join(", ", g.Select(r => (int)((TimeSpan)r["BeginTime"]).TotalSeconds + "/" + r["N"])))));
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog SINCE 0 UNTIL 100000 seconds TIMESERIES 1 ms")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 900000000000 seconds ago TIMESERIES 1 ms")]
        public void TooManyBucketsIsASqlException(string nrql)
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time));

            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => query.Evaluate(GetSamples()));

            // Assert
            Assert.AreEqual("TIMESERIES 1 ms can't be used because it splits the window into more than 1000000 buckets.", e.Message);
            Assert.AreEqual(nrql.IndexOf("1 ms", StringComparison.Ordinal), e.Start);
            Assert.AreEqual("1 ms".Length, e.Length);
        }

        [TestMethod]
        public void Facet()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, max(DriveSpin) AS TopSpin FROM shipslog FACET DriveStage");

            // Assert
            Assert.HasCount(5, rows);
            var stageTwo = rows.Single(r => (int)r["DriveStage"] == 2);
            Assert.AreEqual(2, stageTwo["N"]);
            Assert.AreEqual(6200, stageTwo["TopSpin"]);
        }

        [TestMethod]
        public void FacetOnTwoFields()
        {
            // Arrange
            var expectedFacets = GetSamples().Select(s => new { s.DriveStage, s.Quantum }).Distinct().Count();

            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog FACET DriveStage, Quantum");

            // Assert
            Assert.AreEqual(expectedFacets, rows.Count);
        }

        [TestMethod]
        public void FacetFieldAlsoSelected()
        {
            // Act
            var rows = Run("SELECT DriveStage, count(*) AS N FROM shipslog FACET DriveStage");

            // Assert
            Assert.HasCount(5, rows);
        }

        [TestMethod]
        [DataRow("SELECT spin, count(*) AS N FROM shipslog FACET buckets(DriveSpin, 8000, 2) AS spin", "spin")]
        [DataRow("SELECT [SPIN], count(*) AS N FROM shipslog FACET buckets(DriveSpin, 8000, 2) AS spin", "spin")]
        [DataRow("SELECT buckets(DriveSpin, 8000, 2) AS spin, count(*) AS N FROM shipslog FACET buckets(DriveSpin, 8000, 2) AS spin", "spin")]
        [DataRow("SELECT BUCKETS(DriveSpin, 8000, 2), count(*) AS N FROM shipslog FACET buckets(DriveSpin, 8000, 2) AS spin", "spin")]
        [DataRow("SELECT [DriveStage], count(*) AS N FROM shipslog FACET DriveStage", "DriveStage")]
        [DataRow("SELECT DriveStage, count(*) AS N FROM shipslog FACET [DriveStage]", "DriveStage")]
        public void SelectedFacetIsNamedByItsNameOrExpression(string nrql, string facet)
        {
            // Act
            var rows = Run(nrql);

            // Assert
            Assert.AreEqual(8, rows.Sum(r => (int)r["N"]));
            Assert.IsTrue(rows.All(r => r.Count == 2 && r.ContainsKey(facet)));
        }

        [TestMethod]
        public void FacetWithTimeseries()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog FACET Quantum TIMESERIES 2 seconds");

            // Assert
            // 0-2 s: ids 1-4 (Quantum on id 4), 2-4 s: ids 5-8 (Quantum on 5 and 7)
            Assert.HasCount(4, rows);
            var late = rows.Where(r => (TimeSpan)r["BeginTime"] == TimeSpan.FromSeconds(2)).ToDictionary(r => (bool)r["Quantum"], r => r["TopSpin"]);
            Assert.AreEqual(7900, late[true]);
            Assert.AreEqual(3100, late[false]);
        }

        [TestMethod]
        public void SessionSplitsRowsAtALongerGap()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT min(PlasmaPressure) AS Low, max(PlasmaPressure) AS High, rate(count(*), 1 second) AS R FROM shipslog SESSION 1 second", s => TimeSpan.FromSeconds(s.Time));
            var samples = GetSamples().Where(s => s.Id != 4 && s.Id != 5).ToList();

            // Act
            var rows = query.Evaluate(samples);

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.Zero, TimeSpan.FromSeconds(2.5) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3.5) }, Column(rows, "EndTime"));
            CollectionAssert.AreEqual(new object[] { 30.5, 29.9 }, Column(rows, "Low"));
            CollectionAssert.AreEqual(new object[] { 85.2, 92.0 }, Column(rows, "High"));
            CollectionAssert.AreEqual(new object[] { 3.0, 3.0 }, Column(rows, "R"));
        }

        [TestMethod]
        [DataRow("1 second")]
        [DataRow("500 ms")]
        public void SessionKeepsRowsWithinTheGapTogether(string gap)
        {
            // Act
            var row = Run("SELECT count(*) AS N FROM shipslog SESSION " + gap).Single();

            // Assert
            Assert.AreEqual(8, row["N"]);
            Assert.AreEqual(TimeSpan.Zero, row["BeginTime"]);
            Assert.AreEqual(TimeSpan.FromSeconds(3.5), row["EndTime"]);
        }

        [TestMethod]
        public void WhereFiltersBeforeSessionSoEachPullIsARow()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, max(DriveSpin) AS TopSpin FROM shipslog WHERE PlasmaPressure > 90 SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(rows, "EndTime"));
            CollectionAssert.AreEqual(new object[] { 2, 1 }, Column(rows, "N"));
            CollectionAssert.AreEqual(new object[] { 7900, 5600 }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void MathFunctionInsideAnAggregateInASession()
        {
            // Act
            var rows = Run("SELECT max(abs(DriveSpin - 5000)) AS Off FROM shipslog WHERE PlasmaPressure > 90 SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { 2900, 600 }, Column(rows, "Off"));
        }

        [TestMethod]
        public void FacetWithSession()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog FACET Quantum SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { true, true, false, false, false }, Column(rows, "Quantum"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), TimeSpan.Zero, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(3.5) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 7900, 5600, 4800, 3100, 850 }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void CompareWithSession()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, max(DriveSpin) AS TopSpin FROM shipslog WHERE PlasmaPressure > 50 SINCE 2 UNTIL 4 SESSION 500 ms COMPARE WITH 2 seconds ago");

            // Assert
            CollectionAssert.AreEqual(new object[] { "current", "current", "previous" }, Column(rows, "Comparison"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(0.5) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1.5) }, Column(rows, "EndTime"));
            CollectionAssert.AreEqual(new object[] { 1, 1, 3 }, Column(rows, "N"));
            CollectionAssert.AreEqual(new object[] { 7900, 5600, 6200 }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void SinceAndUntilTrimSessions()
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog WHERE PlasmaPressure > 50 SINCE 1 UNTIL 3 SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2) }, Column(rows, "EndTime"));
            CollectionAssert.AreEqual(new object[] { 3 }, Column(rows, "N"));
        }

        [TestMethod]
        public void LimitKeepsTopFacetsAcrossSessions()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog FACET Quantum LIMIT 1 SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { true, true }, Column(rows, "Quantum"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(rows, "EndTime"));
            CollectionAssert.AreEqual(new object[] { 7900, 5600 }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void EmptyBucketsAreFilled()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, average(PlasmaPressure) AS M FROM shipslog WHERE Quantum = TRUE TIMESERIES 1 second");

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 0, 1, 1, 1 }, Column(rows, "N"));
            CollectionAssert.AreEqual(new object[] { null, 98.7, 101.3, 92.0 }, Column(rows, "M"));
        }

        [TestMethod]
        public void DottedChannelNamesReadDictionaryRows()
        {
            // Arrange
            var samples = GetSamples()
                .Select(s => (IDictionary<string, object>)new Dictionary<string, object>
                {
                    ["Time"] = s.Time,
                    ["Drive.Spin"] = s.DriveSpin,
                    ["Drive.Stage"] = s.DriveStage,
                })
                .ToList();
            var query = new TimeSeriesQuery<IDictionary<string, object>>(
                "SELECT max(Drive.Spin) AS Top, count(*) AS N FROM shipslog WHERE Drive.Stage >= 2 TIMESERIES 1 second",
                r => TimeSpan.FromSeconds((double)r["Time"]));

            // Act
            var rows = query.Evaluate(samples);

            // Assert
            CollectionAssert.AreEqual(new object[] { null, 6200, 7900, 5600 }, Column(rows, "Top"));
            CollectionAssert.AreEqual(new object[] { 0, 2, 2, 1 }, Column(rows, "N"));
        }

        [TestMethod]
        public void NoMatchingRowsGivesZeroCountAndNullAggregates()
        {
            // Act
            var row = Run("SELECT count(*) AS N, average(DriveSpin) AS A, sum(DriveSpin) AS S FROM shipslog WHERE DriveSpin > 99999").Single();

            // Assert
            Assert.AreEqual(0, row["N"]);
            Assert.IsNull(row["A"]);
            Assert.AreEqual(0.0, row["S"]);
        }

        [TestMethod]
        public void WholeLiteralsBeyondInt32CompareAsLong()
        {
            // Act
            var row = Run("SELECT count(*) AS N FROM shipslog WHERE DriveSpin > 99999999999").Single();

            // Assert
            Assert.AreEqual(0, row["N"]);
        }

        [TestMethod]
        public void NoMatchingFacetsGiveNoRows()
        {
            // Act
            var rows = Run("SELECT count(*) FROM shipslog WHERE DriveSpin > 99999 FACET DriveStage");

            // Assert
            Assert.IsEmpty(rows);
        }

        [TestMethod]
        public void EmptySourceGivesNoRows()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT count(*) FROM shipslog", s => TimeSpan.Zero);
            var source = new List<Sample>();

            // Act
            var rows = query.Evaluate(source);

            // Assert
            Assert.IsEmpty(rows);
        }

        [TestMethod]
        public void SinceAndUntilAreAbsoluteOffsets()
        {
            // Act
            var windowCount = Run("SELECT count(*) AS N FROM shipslog SINCE 1 UNTIL 3").Single()["N"];
            var sinceCount = Run("SELECT count(*) AS N FROM shipslog SINCE 1 second").Single()["N"];
            var untilCount = Run("SELECT count(*) AS N FROM shipslog UNTIL 1000 ms").Single()["N"];

            // Assert
            // [1 s, 3 s): ids 3 to 6
            Assert.AreEqual(4, windowCount);
            Assert.AreEqual(6, sinceCount);
            Assert.AreEqual(2, untilCount);
        }

        [TestMethod]
        public void AgoIsRelativeToTheNewestRow()
        {
            // Act
            var sinceAgoCount = Run("SELECT count(*) AS N FROM shipslog SINCE 1 second ago").Single()["N"];
            var untilAgoCount = Run("SELECT count(*) AS N FROM shipslog UNTIL 3 seconds ago").Single()["N"];

            // Assert
            Assert.AreEqual(2, sinceAgoCount);
            Assert.AreEqual(2, untilAgoCount);
        }

        [TestMethod]
        public void ClausesCanComeInAnyOrderAndAnyCase()
        {
            // Arrange
            var expected = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog WHERE DriveStage > 0 FACET Quantum SINCE 1 TIMESERIES 1 second");

            // Act
            var shuffled = Run("select max(DriveSpin) as TopSpin from shipslog timeseries 1 second\nfacet Quantum since 1 where DriveStage > 0");

            // Assert
            Assert.HasCount(expected.Count, shuffled);
            for (var i = 0; i < expected.Count; i++)
            {
                CollectionAssert.AreEquivalent(expected[i].ToList(), shuffled[i].ToList());
            }
        }

        [TestMethod]
        public void KeywordsMatchInAnyCulture()
        {
            // Arrange
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            try
            {
                // no other test queries TimeSpan items, so the keyword and COMPARE WITH patterns are built under tr-TR
                var source = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(100) };
                var query = new TimeSeriesQuery<TimeSpan>("select count(*) as n from shipslog since 60 until 120 timeseries 1 MINUTE compare with 1 minute", t => t);

                // Act
                var rows = query.Evaluate(source);

                // Assert
                CollectionAssert.AreEqual(new object[] { 3, 1 }, Column(rows, "n"));
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        [TestMethod]
        public void KeywordsInsideStringsAndBracketsAreIgnored()
        {
            // Arrange
            var source = new[] { new Dictionary<string, object> { { "since", 1 } }, new Dictionary<string, object> { { "since", 5 } } };
            var query = new TimeSeriesQuery<Dictionary<string, object>>("SELECT max([since]) AS M FROM shipslog", d => TimeSpan.Zero);

            // Act
            var stringRow = Run("SELECT count(*) AS N FROM shipslog WHERE Note <> 'since limit facet'").Single();
            var bracketRow = query.Evaluate(source).Single();

            // Assert
            Assert.AreEqual(7, stringRow["N"]);
            Assert.AreEqual(5, bracketRow["M"]);
        }

        [TestMethod]
        public void CompiledQueryRerunsOnLiveData()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT max(DriveSpin) AS TopSpin FROM shipslog SINCE 1 second ago", s => TimeSpan.FromSeconds(s.Time));
            var live = GetSamples().Take(5).ToList();

            // Act
            var firstTopSpin = query.Evaluate(live).Single()["TopSpin"];
            live.AddRange(GetSamples().Skip(5));
            var secondTopSpin = query.Evaluate(live).Single()["TopSpin"];

            // Assert
            Assert.AreEqual(7900, firstTopSpin);
            Assert.AreEqual(5600, secondTopSpin);
        }

        [TestMethod]
        public void WorksWithDictionaryRows()
        {
            // Arrange
            var source = GetSamples().Select(s => (IDictionary<string, object>)new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { { "id", s.Id }, { "drivespin", s.DriveSpin }, { "drivestage", s.DriveStage } });
            var query = new TimeSeriesQuery<IDictionary<string, object>>("SELECT max(drivespin) AS TopSpin FROM shipslog FACET drivestage", d => TimeSpan.FromSeconds((int)d["id"]));

            // Act
            var rows = query.Evaluate(source);

            // Assert
            Assert.HasCount(5, rows);
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 0 seconds", "TIMESERIES ")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES fast", "TIMESERIES ")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 1 second ago", "TIMESERIES ")]
        [DataRow("SELECT count(*) FROM shipslog SESSION 0 seconds", "SESSION 0 seconds can't be used because it isn't a positive gap.")]
        [DataRow("SELECT count(*) FROM shipslog SESSION -1 second", "SESSION -1 second can't be used because it isn't a duration")]
        [DataRow("SELECT count(*) FROM shipslog SESSION 1 second ago", "SESSION 1 second ago can't be used because it isn't a positive gap.")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 1 second SESSION 1 second", "SESSION and TIMESERIES ")]
        [DataRow("SELECT count(*) FROM shipslog SINCE yesterday", "SINCE ")]
        [DataRow("SELECT count(*) FROM shipslog LIMIT 0", "LIMIT ")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 1 second LIMIT 5", "LIMIT ")]
        [DataRow("SELECT count(*), DriveSpin FROM shipslog", "'DriveSpin' can't be selected alongside aggregates because it isn't an aggregate or a FACET field.")]
        [DataRow("SELECT count(*), DriveSpin AS DriveStage FROM shipslog FACET DriveStage", "'DriveSpin' can't be selected alongside aggregates because it isn't an aggregate or a FACET field.")]
        [DataRow("SELECT DriveSpin FROM shipslog TIMESERIES 1 second", "FACET, TIMESERIES, and SESSION ")]
        [DataRow("SELECT DriveSpin FROM shipslog FACET DriveStage", "FACET, TIMESERIES, and SESSION ")]
        [DataRow("SELECT DriveSpin FROM shipslog SESSION 1 second", "FACET, TIMESERIES, and SESSION ")]
        [DataRow("SELECT percentile(DriveSpin) FROM shipslog", "percentile can't be calculated because here it takes 2 arguments, not 1.")]
        [DataRow("SELECT percentile(DriveSpin, 101) FROM shipslog", "101 can't be used as a percentile because it isn't between 0 and 100.")]
        [DataRow("SELECT percentile(DriveSpin, 5, 95) - min(DriveSpin) FROM shipslog", "percentile can't be calculated because here it takes 2 arguments, not 3.")]
        [DataRow("SELECT rate(DriveSpin, 1 second) FROM shipslog", "rate can't be calculated because its first argument, DriveSpin, isn't an aggregate.")]
        [DataRow("SELECT rate(count(*), 0 seconds) FROM shipslog", "rate can't be calculated because its second argument, 0 seconds, isn't a positive duration.")]
        [DataRow("SELECT derivative(DriveSpin) FROM shipslog", "derivative can't be calculated because it takes 2 arguments, not 1.")]
        [DataRow("SELECT derivative(, 1 second) FROM shipslog", "derivative can't be calculated because its first argument is empty.")]
        [DataRow("SELECT derivative(DriveSpin, 0 seconds) FROM shipslog", "derivative can't be calculated because its second argument, 0 seconds, isn't a positive duration.")]
        [DataRow("SELECT derivative(DriveSpin, 1 second ago) FROM shipslog", "derivative can't be calculated because its second argument, 1 second ago, isn't a positive duration.")]
        [DataRow("SELECT derivative(DriveSpin, -1 second) FROM shipslog", "derivative -1 second can't be used because it isn't a duration")]
        [DataRow("SELECT average() FROM shipslog", "average can't be calculated because it takes 1 argument, not 0.")]
        [DataRow("SELECT count(*) FROM shipslog COMPARE WITH 1 second ago", "COMPARE WITH ")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 COMPARE 1 second", "COMPARE WITH ")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 SINCE 2", "The query can't be read because it has more than one SINCE clause.")]
        [DataRow("SELECT count(*) FROM shipslog GROUP BY DriveStage", "GROUP ")]
        [DataRow("SELECT count(*) FROM shipslog ORDER BY DriveSpin", "ORDER ")]
        [DataRow("SELECT average(Warp) FROM shipslog TIMESERIES 1 second", "Warp can't be read because it isn't a field of Sample.")]
        [DataRow("SELECT count(*) FROM shipslog WHERE Warp > 1", "Warp can't be read because it isn't a field of Sample.")]
        [DataRow("SELECT count(*) FROM shipslog WHERE DriveSpin >", "SQL parse error:")]
        [DataRow("SELECT FROM shipslog", "The query can't be read because it doesn't start with SELECT")]
        public void InvalidQueriesThrowSqlException(string nrql, string message)
        {
            // Act & Assert
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));
            Assert.IsTrue(e.Message.StartsWith(message, StringComparison.Ordinal), e.Message);
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog GROUP BY DriveStage", "GROUP")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 SINCE 2", "SINCE")]
        [DataRow("SELECT FROM shipslog", "SELECT FROM shipslog")]
        [DataRow("SELECT count(*) FROM shipslog SINCE yesterday", "yesterday")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 hou", "1 hou")]
        [DataRow("SELECT count(*) FROM shipslog UNTIL 2 days", "2 days")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 COMPARE 1 second", "1 second")]
        [DataRow("SELECT count(*) FROM shipslog COMPARE WITH 1 second ago", "WITH 1 second ago")]
        [DataRow("SELECT count(*) FROM shipslog SINCE 1 COMPARE WITH soon", "soon")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES fast", "fast")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 0 seconds", "0 seconds")]
        [DataRow("SELECT count(*) FROM shipslog SESSION 1 second ago", "1 second ago")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES 1 second SESSION 2 seconds", "2 seconds")]
        [DataRow("SELECT count(*) FROM shipslog LIMIT 0", "0")]
        [DataRow("SELECT count(*) FROM shipslog LIMIT 5", "5")]
        [DataRow("SELECT DriveSpin FROM shipslog TIMESERIES 1 second", "DriveSpin")]
        public void ClauseErrorsCarryTheirPosition(string nrql, string text)
        {
            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));

            // Assert
            Assert.AreEqual(nrql.LastIndexOf(text, StringComparison.Ordinal), e.Start);
            Assert.AreEqual(text.Length, e.Length);
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog SINCE")]
        [DataRow("SELECT count(*) FROM shipslog TIMESERIES ")]
        [DataRow("SELECT count(*) FROM shipslog LIMIT\n")]
        [DataRow("")]
        public void IncompleteQueriesPointAtTheirEnd(string nrql)
        {
            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));

            // Assert
            Assert.AreEqual(nrql.Length, e.Start);
            Assert.AreEqual(0, e.Length);
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog WHERE DriveSpin >", "")]
        [DataRow("SELECT count(*) FROM shipslog WHERE Note = 'Kaylon", "'")]
        [DataRow("SELECT count(*), DriveSpin FROM shipslog", "DriveSpin")]
        [DataRow("SELECT percentile(DriveSpin, 101) FROM shipslog", "percentile(DriveSpin, 101)")]
        [DataRow("SELECT max(Warp) FROM shipslog", "Warp")]
        [DataRow("SELECT count(*) FROM shipslog WHERE Warp > 1", "Warp")]
        public void ExpressionErrorsCarryTheirPosition(string nrql, string text)
        {
            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));

            // Assert
            Assert.AreEqual(nrql.LastIndexOf(text, StringComparison.Ordinal), e.Start);
            Assert.AreEqual(text.Length, e.Length);
        }

        [TestMethod]
        public void ClausesKeepTheirKeywordTextAndPosition()
        {
            // Arrange
            const string Nrql = "SELECT max(DriveSpin) AS TopSpin FROM shipslog WHERE DriveStage > 0 FACET Quantum SINCE 1 second ago UNTIL 3 TIMESERIES 1 second COMPARE WITH 2 seconds ago LIMIT 2";
            var expectedKeywords = new[] { "SELECT", "FROM", "WHERE", "FACET", "SINCE", "UNTIL", "TIMESERIES", "COMPARE", "LIMIT" };
            var expectedTexts = new[] { "max(DriveSpin) AS TopSpin", "shipslog", "DriveStage > 0", "Quantum", "1 second ago", "3", "1 second", "WITH 2 seconds ago", "2" };
            var expectedStarts = new[] { 7, 38, 53, 74, 88, 107, 120, 137, 162 };

            // Act
            var clauses = TimeSeriesSyntaxTree.Parse(Nrql).Clauses;

            // Assert
            CollectionAssert.AreEqual(expectedKeywords, clauses.Select(c => c.Keyword).ToArray());
            CollectionAssert.AreEqual(expectedTexts, clauses.Select(c => c.Text).ToArray());
            CollectionAssert.AreEqual(expectedStarts, clauses.Select(c => c.Start).ToArray());
        }

        [TestMethod]
        [DataRow("select count(*) as N from [ships log]\n  since   2\tuntil 4 ")]
        [DataRow("SELECT Id FROM shipslog WHERE Note <> 'since limit' LIMIT 2")]
        [DataRow("SELECT count(*) FROM shipslog FACET Quantum, cases(DriveSpin < 3000 AS 'a', DriveSpin >= 3000 AS 'b') SESSION 1 second")]
        public void EachClauseTextIsWhereItsStartSays(string nrql)
        {
            // Act
            var clauses = TimeSeriesSyntaxTree.Parse(nrql).Clauses;

            // Assert
            foreach (var clause in clauses)
            {
                Assert.AreEqual(clause.Text, nrql.Substring(clause.Start, clause.Text.Length));
                Assert.IsTrue(nrql.Substring(0, clause.Start).TrimEnd().EndsWith(clause.Keyword, StringComparison.OrdinalIgnoreCase), clause.Keyword);
            }
        }

        [TestMethod]
        public void AbsentClausesAreMissingAndNull()
        {
            // Arrange
            var expectedKeywords = new[] { "SELECT", "FROM" };

            // Act
            var query = TimeSeriesSyntaxTree.Parse("SELECT Id FROM shipslog");

            // Assert
            CollectionAssert.AreEqual(expectedKeywords, query.Clauses.Select(c => c.Keyword).ToArray());
            Assert.IsNull(query.Since);
            Assert.IsNull(query.Until);
            Assert.IsNull(query.TimeSeries);
            Assert.IsNull(query.Session);
            Assert.IsNull(query.Compare);
            Assert.IsNull(query.Limit);
        }

        [TestMethod]
        public void ClauseValuesAreParsed()
        {
            // Act
            var buckets = TimeSeriesSyntaxTree.Parse("SELECT max(DriveSpin) FROM shipslog FACET Quantum SINCE 90 seconds ago UNTIL 500 ms TIMESERIES 2 seconds COMPARE WITH 1 minute LIMIT 3");
            var sessions = TimeSeriesSyntaxTree.Parse("SELECT count(*) FROM shipslog SINCE 1 h SESSION 1.5 s COMPARE WITH 1 hour ago");

            // Assert
            Assert.AreEqual(TimeSpan.FromSeconds(90), buckets.Since.Offset);
            Assert.IsTrue(buckets.Since.Ago);
            Assert.AreEqual(TimeSpan.FromMilliseconds(500), buckets.Until.Offset);
            Assert.IsFalse(buckets.Until.Ago);
            Assert.AreEqual(TimeSpan.FromSeconds(2), buckets.TimeSeries);
            Assert.IsNull(buckets.Session);
            Assert.AreEqual(TimeSpan.FromMinutes(1), buckets.Compare);
            Assert.AreEqual(3, buckets.Limit);
            Assert.AreEqual(TimeSpan.FromHours(1), sessions.Since.Offset);
            Assert.IsFalse(sessions.Since.Ago);
            Assert.IsNull(sessions.Until);
            Assert.IsNull(sessions.TimeSeries);
            Assert.AreEqual(TimeSpan.FromSeconds(1.5), sessions.Session);
            Assert.AreEqual(TimeSpan.FromHours(1), sessions.Compare);
        }

        [TestMethod]
        [DataRow("SELECT Id, PlasmaPressure * 2 AS P FROM shipslog")]
        [DataRow("SELECT Id FROM shipslog SINCE 2 COMPARE WITH 2 seconds")]
        [DataRow("SELECT count(*) AS N, average(DriveSpin) FROM shipslog")]
        [DataRow("SELECT DriveStage, max(DriveSpin) AS TopSpin FROM shipslog FACET DriveStage, Quantum")]
        [DataRow("SELECT count(*) AS DriveStage, min(Id) FROM shipslog FACET DriveStage")]
        [DataRow("SELECT percentile(DriveSpin, 5, 95) AS P FROM shipslog TIMESERIES 1 second")]
        [DataRow("SELECT count(*) AS N FROM shipslog FACET Quantum SESSION 500 ms")]
        [DataRow("SELECT count(*) AS N FROM shipslog SINCE 2 UNTIL 4 TIMESERIES 1 second COMPARE WITH 2 seconds ago")]
        public void ColumnsAreTheKeysOfEachRow(string nrql)
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time));

            // Act
            var rows = query.Evaluate(GetSamples());

            // Assert
            Assert.IsNotEmpty(rows);
            foreach (var row in rows)
            {
                CollectionAssert.AreEqual(query.Plan.Columns.ToList(), row.Keys.ToList());
            }
        }

        [TestMethod]
        public void ParseReadsAsFarAsItCan()
        {
            // Arrange
            const string Nrql = "SELECT average(DriveSpin) AS A, max(PlasmaPressure) FROM shipslog FACET Quantum AS Q SINCE 1 hou TIMESERIES 1 second";
            var expectedKeywords = new[] { "SELECT", "FROM", "FACET", "SINCE", "TIMESERIES" };

            // Act
            var syntax = TimeSeriesSyntaxTree.Parse(Nrql);

            // Assert
            Assert.AreEqual("1 hou", Nrql.Substring(syntax.Error.Start, syntax.Error.Length));
            CollectionAssert.AreEqual(expectedKeywords, syntax.Clauses.Select(c => c.Keyword).ToArray());
            CollectionAssert.AreEqual(new object[] { "average(DriveSpin)/A/average", "max(PlasmaPressure)//max" }, syntax.Select.Select(i => i.Text + "/" + i.Alias + "/" + string.Join(",", i.Aggregates.Select(a => a.FunctionName))).ToArray());
            CollectionAssert.AreEqual(new object[] { "Quantum/Q" }, syntax.Facets.Select(i => i.Text + "/" + i.Alias).ToArray());
            Assert.IsNull(syntax.Since);
            Assert.AreEqual(TimeSpan.FromSeconds(1), syntax.TimeSeries);
        }

        [TestMethod]
        public void ParseOfEveryPrefixOfAQueryNeverThrows()
        {
            // Arrange
            const string Nrql = "SELECT max(DriveSpin) - min(DriveSpin) AS Spread, percentile(PlasmaPressure, 5, 95) FROM shipslog WHERE Note <> 'Union, Point' AND DriveStage > 0 FACET cases(FuelMix < 13 AS 'rich', FuelMix >= 13 AS 'lean') AS Mix SINCE 2 seconds ago UNTIL 4 TIMESERIES 500 ms COMPARE WITH 1 second LIMIT 2";

            // Act
            var parsed = Enumerable.Range(0, Nrql.Length + 1).Select(n => TimeSeriesSyntaxTree.Parse(Nrql.Substring(0, n))).ToList();

            // Assert
            Assert.IsNull(parsed[^1].Error);
            Assert.IsTrue(parsed.Select((syntax, length) => syntax.Error == null || syntax.Error.Start <= length).All(inside => inside));
        }

        [TestMethod]
        [DataRow("SELECT max(DriveSpin) AS TopSpin FROM shipslog WHERE DriveStage > 0 FACET Quantum, buckets(PlasmaPressure, 100, 4) AS P SINCE 1 second ago UNTIL 3 TIMESERIES 1 second COMPARE WITH 2 seconds ago LIMIT 2")]
        [DataRow("SELECT Id, PlasmaPressure * 2 AS Double FROM shipslog SINCE 1 SESSION 500 ms LIMIT 3")]
        [DataRow("SELECT count(*) FROM shipslog WHERE DriveSpin >")]
        public void ParseReadsWhatTheQueryRuns(string nrql)
        {
            // Arrange
            var run = new TimeSeriesSyntaxTree[1];

            // Act
            var parsed = TimeSeriesSyntaxTree.Parse(nrql);
            var thrown = Record(() => run[0] = new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)).Plan.Syntax);

            // Assert
            Assert.AreEqual(thrown?.Message, parsed.Error?.Message);
            if (run[0] != null)
            {
                Assert.AreEqual(Describe(run[0]), Describe(parsed));
            }
        }

        [TestMethod]
        public void SelectAndFacetItemsKeepTheirTextAliasAggregatesAndPosition()
        {
            // Arrange
            const string Nrql = "SELECT max(DriveSpin) - min(DriveSpin) AS Spread, percentile(DriveSpin, 5, 95), DriveStage FROM shipslog FACET DriveStage, buckets(PlasmaPressure, 100, 4) AS [Plasma axis]";
            var expectedSelect = new object[] { "max(DriveSpin) - min(DriveSpin)/Spread/max,min", "percentile(DriveSpin, 5, 95)//percentile", "DriveStage//" };
            var expectedFacets = new object[] { "DriveStage/", "buckets(PlasmaPressure, 100, 4)/Plasma axis" };

            // Act
            var syntax = TimeSeriesSyntaxTree.Parse(Nrql);

            // Assert
            Assert.IsNull(syntax.Error);
            CollectionAssert.AreEqual(expectedSelect, syntax.Select.Select(i => i.Text + "/" + i.Alias + "/" + string.Join(",", i.Aggregates.Select(a => a.FunctionName))).ToArray());
            CollectionAssert.AreEqual(expectedFacets, syntax.Facets.Select(i => i.Text + "/" + i.Alias).ToArray());
            Assert.IsTrue(syntax.Select.Concat(syntax.Facets).All(i => Nrql.Substring(i.Start, i.Text.Length) == i.Text));
            Assert.AreEqual(Nrql.IndexOf(", DriveStage FROM", StringComparison.Ordinal) + 2, syntax.Select[2].Start);
            Assert.AreEqual(Nrql.IndexOf("FACET DriveStage", StringComparison.Ordinal) + 6, syntax.Facets[0].Start);
        }

        [TestMethod]
        public void NamesAreTheMembersTheExpressionsRead()
        {
            // Arrange
            const string Nrql = "SELECT max(DriveSpin) AS m, rate(count(*), 1 second), derivative(PlasmaPressure, 1 minute), latest(Id) FROM shipslog WHERE Note <> 'Quantum' AND DriveStage > 0 FACET cases(FuelMix < 13 AS 'rich', FuelMix >= 13 AS 'lean') AS Mix, buckets(DriveStage, 10, 2) SINCE 1 second ago";
            var expected = new object[] { "DriveSpin", "PlasmaPressure", "Id", "Note", "DriveStage", "FuelMix", "FuelMix", "DriveStage" };

            // Act
            var parsed = TimeSeriesSyntaxTree.Parse(Nrql);
            var run = new TimeSeriesQuery<Sample>(Nrql, s => TimeSpan.FromSeconds(s.Time)).Plan.Syntax;

            // Assert
            CollectionAssert.AreEqual(expected, parsed.Names.Select(n => n.LookupId).ToArray());
            Assert.IsTrue(parsed.Names.All(n => Nrql.Substring(n.Start, n.Length) == n.LookupId));
            CollectionAssert.AreEqual(parsed.Names.Select(n => n.Start).ToArray(), run.Names.Select(n => n.Start).ToArray());
        }

        [TestMethod]
        public void NamesLeaveOutAFunctionCallThatDidNotParse()
        {
            // Act
            var names = TimeSeriesSyntaxTree.Parse("SELECT max(DriveSpin) FROM shipslog WHERE abs(PlasmaPressure) >").Names;

            // Assert
            CollectionAssert.AreEqual(new object[] { "DriveSpin" }, names.Select(n => n.LookupId).ToArray());
        }

        [TestMethod]
        public void TokensKnowTheDialectsKeywords()
        {
            // Arrange
            const string Nrql = "SELECT average(DriveSpin) FROM shipslog FACET Quantum SINCE 1 hour ago COMPARE WITH 1 hour ago";

            // Act
            var tokens = TimeSeriesSyntaxTree.Parse(Nrql).Tokens;

            // Assert
            CollectionAssert.AreEqual(new object[] { "SELECT", "FROM", "FACET", "SINCE", "ago", "COMPARE", "WITH", "ago" }, tokens.Where(t => t.Kind == SqlTokenKind.Keyword).Select(t => t.Text).ToArray());
            CollectionAssert.AreEqual(new object[] { "average" }, tokens.Where(t => t.Kind == SqlTokenKind.FunctionName).Select(t => t.Text).ToArray());
        }

        [TestMethod]
        public void ListedDialectWordsAreWhatTheQueryKnows()
        {
            // Arrange
            var clauseKeywords = TimeSeriesSyntaxTree.Keywords.Where(k => k != "WITH" && k != "AGO").ToList();

            // Act
            var read = clauseKeywords.Select(k => TimeSeriesSyntaxTree.Parse("SELECT Id FROM shipslog " + k + " x").Clauses[^1].Keyword).ToList();

            // Assert
            CollectionAssert.AreEqual(clauseKeywords, read);
            Assert.Contains("percentile", TimeSeriesSyntaxTree.Aggregates);
            Assert.Contains("uniqueCount", TimeSeriesSyntaxTree.Aggregates);
            CollectionAssert.AreEqual(new object[] { "buckets", "cases" }, TimeSeriesSyntaxTree.Functions.ToArray());
        }

        private static SqlException Record(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (SqlException e)
            {
                return e;
            }
        }

        private static string Describe(TimeSeriesSyntaxTree syntax)
        {
            return string.Join(
                " | ",
                string.Join(", ", syntax.Clauses.Select(c => c.Keyword + "@" + c.Start + "=" + c.Text)),
                string.Join(", ", syntax.Select.Concat(syntax.Facets).Select(i => i.Text + "@" + i.Start + "/" + i.Alias + "/" + string.Join(",", i.Aggregates.Select(a => a.FunctionName)))),
                string.Join(", ", syntax.Names.Select(n => n.LookupId + "@" + n.Start)),
                syntax.Since?.Offset + "/" + syntax.Since?.Ago + "/" + syntax.Until?.Offset + "/" + syntax.TimeSeries + "/" + syntax.Session + "/" + syntax.Compare + "/" + syntax.Limit);
        }

        [TestMethod]
        public void RewriteSeesEachExpression()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT max(Twice), count(*) AS N FROM shipslog WHERE Twice > 10000", s => TimeSpan.Zero, Rename("Twice", "DriveSpin * 2"));

            // Act
            var row = query.Evaluate(GetSamples()).Single();

            // Assert
            Assert.AreEqual(15800, row["max(Twice)"]);
            Assert.AreEqual(3, row["N"]);
        }

        private static Func<ExpressionNode, ExpressionNode> Rename(string name, string expression)
        {
            var replacement = SqlSyntaxTree.ParseExpression(expression).Root;

            return e => (ExpressionNode)e.Replace(n => n is NodeWithId id && id.Function == null && id.Id.LookupId == name ? replacement : null);
        }

        [TestMethod]
        public void RewriteGetsEachExpressionOnce()
        {
            // Arrange
            var seen = new List<string>();
            var rewrite = (ExpressionNode expression) =>
            {
                seen.Add(expression.ToSql());
                return expression;
            };
            var expected = new[] { "Quantum", "DriveSpin", "DriveStage < 2", "DriveStage >= 2", "DriveSpin", "PlasmaPressure", "agg0 - agg1", "FuelMix", "DriveStage > 0", "Id", "PlasmaPressure * 2" };

            // Act
            _ = new TimeSeriesQuery<Sample>("SELECT max(DriveSpin) - min(PlasmaPressure) AS Spread, average(FuelMix) FROM shipslog WHERE DriveStage > 0 FACET Quantum, buckets(DriveSpin, 8000, 4), cases(DriveStage < 2 AS 'Krill', DriveStage >= 2 AS 'Kaylon')", s => TimeSpan.Zero, rewrite);
            _ = new TimeSeriesQuery<Sample>("SELECT Id, PlasmaPressure * 2 AS M FROM shipslog", s => TimeSpan.Zero, rewrite);

            // Assert
            CollectionAssert.AreEquivalent(expected, seen);
        }

        [TestMethod]
        public void DefaultColumnNamesAreTheirText()
        {
            // Act
            var row = Run("SELECT average(DriveSpin), count(*) FROM shipslog").Single();

            // Assert
            Assert.AreEqual(3975.0, row["average(DriveSpin)"]);
            Assert.AreEqual(8, row["count(*)"]);
        }

        [TestMethod]
        public void AvgAndAverageAreTheSame()
        {
            // Act
            var row = Run("SELECT avg(DriveSpin) AS A, average(DriveSpin) AS B FROM shipslog").Single();

            // Assert
            Assert.AreEqual(row["A"], row["B"]);
        }

        [TestMethod]
        public void StddevOfOneValueIsNull()
        {
            // Act
            var stddev = Run("SELECT stddev(DriveSpin) AS S FROM shipslog WHERE Id = 1").Single()["S"];

            // Assert
            Assert.IsNull(stddev);
        }

        [TestMethod]
        [DataRow(0, 850.0)]
        [DataRow(50, 3950.0)]
        [DataRow(95, 7305.0)]
        [DataRow(100, 7900.0)]
        public void PercentileInterpolatesBetweenRanks(int p, double expected)
        {
            // Act
            var percentile = (double)Run("SELECT percentile(DriveSpin, " + p.ToString(CultureInfo.InvariantCulture) + ") AS P FROM shipslog").Single()["P"];

            // Assert
            // sorted DriveSpin: 850 850 2500 3100 4800 5600 6200 7900
            Assert.AreEqual(expected, percentile, 1e-9);
        }

        [TestMethod]
        public void Median()
        {
            // Act
            var median = Run("SELECT median(DriveSpin) AS M FROM shipslog").Single()["M"];

            // Assert
            Assert.AreEqual(3950.0, median);
        }

        [TestMethod]
        [DataRow("5")]
        [DataRow("3, 1")]
        [DataRow("3, 1, 2")]
        [DataRow("0.1, 0.7, 0.2, 0.4")]
        [DataRow("9, NaN, 1, 4, 7")]
        public void StatisticsKeepLinearInterpolationAndTheSampleDeviation(string list)
        {
            // Arrange
            var values = list.Split(", ").Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToList();
            var sorted = values.OrderBy(v => v).ToList();
            var mean = values.Average();
            var deviation = values.Count < 2 ? (double?)null : Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
            var rows = values.Select(v => (object)v).Append(null).Select(v => (IDictionary<string, object>)new Dictionary<string, object> { ["V"] = v }).ToList();
            var query = new TimeSeriesQuery<IDictionary<string, object>>("SELECT median(V) AS M, percentile(V, 0, 30, 90, 100) AS P, stddev(V) AS S FROM shipslog", r => TimeSpan.Zero);

            // Act
            var row = query.Evaluate(rows).Single();

            // Assert
            Assert.AreEqual(Interpolated(sorted, 50), row["M"]);
            Assert.AreEqual(Interpolated(sorted, 0), row["P.0"]);
            Assert.AreEqual(Interpolated(sorted, 30), (double)row["P.30"], 1e-12);
            Assert.AreEqual(Interpolated(sorted, 90), (double)row["P.90"], 1e-12);
            Assert.AreEqual(Interpolated(sorted, 100), row["P.100"]);
            Assert.AreEqual(deviation.HasValue, row["S"] != null);
            Assert.AreEqual(deviation ?? 0, (double?)row["S"] ?? 0, 1e-12);
        }

        private static double Interpolated(List<double> sorted, double p)
        {
            var rank = p / 100 * (sorted.Count - 1);
            var lower = (int)Math.Floor(rank);
            var upper = (int)Math.Ceiling(rank);

            return sorted[lower] + (sorted[upper] - sorted[lower]) * (rank - lower);
        }

        [TestMethod]
        public void SeveralPercentilesGiveAColumnEach()
        {
            // Act
            var row = Run("SELECT percentile(DriveSpin, 0, 100) FROM shipslog").Single();
            var aliased = Run("SELECT percentile(DriveSpin, 0, 100) AS P FROM shipslog").Single();

            // Assert
            Assert.AreEqual(850.0, row["percentile(DriveSpin, 0)"]);
            Assert.AreEqual(7900.0, row["percentile(DriveSpin, 100)"]);
            Assert.AreEqual(850.0, aliased["P.0"]);
            Assert.AreEqual(7900.0, aliased["P.100"]);
        }

        [TestMethod]
        public void LatestAndEarliestSkipNulls()
        {
            // Act
            var row = Run("SELECT latest(Note) AS LastNote, earliest(DriveSpin) AS FirstDriveSpin, latest(FuelMix) AS LastFuelMix FROM shipslog WHERE Id < 7").Single();

            // Assert
            Assert.AreEqual("Kaylon", row["LastNote"]);
            Assert.AreEqual(850, row["FirstDriveSpin"]);
            Assert.AreEqual(11.8, row["LastFuelMix"]);
        }

        [TestMethod]
        public void RatePerBucket()
        {
            // Act
            var rows = Run("SELECT rate(count(*), 1 second) AS R FROM shipslog TIMESERIES 1 second");

            // Assert
            CollectionAssert.AreEqual(new object[] { 2.0, 2.0, 2.0, 2.0 }, Column(rows, "R"));
        }

        [TestMethod]
        public void RateOverTheWindow()
        {
            // Act
            var countPerMinute = Run("SELECT rate(count(*), 1 minute) AS R FROM shipslog SINCE 0 UNTIL 4").Single()["R"];
            var driveStagePerSecond = Run("SELECT rate(sum(DriveStage), 1 second) AS R FROM shipslog SINCE 0 UNTIL 4").Single()["R"];

            // Assert
            Assert.AreEqual(120.0, countPerMinute);
            Assert.AreEqual(3.75, driveStagePerSecond);
        }

        [TestMethod]
        [DataRow("1 second")]
        [DataRow("5 seconds")]
        [DataRow("1 minute")]
        public void RateSinceAgoIsTheArrivalRate(string duration)
        {
            // Arrange
            var query = new TimeSeriesQuery<int>("SELECT rate(count(*), 1 second) AS R FROM shipslog SINCE " + duration + " ago", value => TimeSpan.FromSeconds(value));
            var source = Enumerable.Range(0, 121);

            // Act
            var rate = query.Evaluate(source).Single()["R"];

            // Assert
            Assert.AreEqual(1.0, rate);
        }

        [TestMethod]
        public void DerivativeOfALinearRamp()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT derivative(DriveSpin, 1 second) AS PerSecond, derivative(DriveSpin, 1 minute) AS PerMinute FROM shipslog", s => TimeSpan.FromSeconds(s.Time));
            var ramp = Enumerable.Range(0, 5).Select(i => new Sample { Id = i, Time = i * 0.5, DriveSpin = 1000 + i * 250 }).ToList();

            // Act
            var row = query.Evaluate(ramp).Single();

            // Assert
            Assert.AreEqual(500.0, row["PerSecond"]);
            Assert.AreEqual(30000.0, row["PerMinute"]);
        }

        [TestMethod]
        [DataRow("500 ms", -250.0)]
        [DataRow("1", -500.0)]
        [DataRow("2 seconds", -1000.0)]
        [DataRow("1 h", -1800000.0)]
        public void DerivativeScalesToTheDuration(string duration, double expected)
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT derivative(DriveSpin, " + duration + ") AS D FROM shipslog", s => TimeSpan.FromSeconds(s.Time));
            var ramp = Enumerable.Range(0, 5).Select(i => new Sample { Id = i, Time = 10 + i * 0.5, DriveSpin = 7000 - i * 250 }).ToList();

            // Act
            var row = query.Evaluate(ramp).Single();

            // Assert
            Assert.AreEqual(expected, row["D"]);
        }

        [TestMethod]
        public void DerivativePerBucket()
        {
            // Act
            var rows = Run("SELECT derivative(DriveSpin, 1 second) AS D FROM shipslog TIMESERIES 1 second");

            // Assert
            CollectionAssert.AreEqual(new object[] { 3300.0, 2800.0, -9600.0, -9500.0 }, Column(rows, "D"));
        }

        [TestMethod]
        public void DerivativePerSession()
        {
            // Act
            var rows = Run("SELECT derivative(DriveSpin, 1 second) AS D, derivative(abs(DriveSpin - 7000), 1 second) AS Off FROM shipslog WHERE PlasmaPressure > 90 SESSION 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { 3400.0, null }, Column(rows, "D"));
            CollectionAssert.AreEqual(new object[] { 200.0, null }, Column(rows, "Off"));
        }

        [TestMethod]
        public void DerivativeSkipsNullValues()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT derivative(FuelMix, 1 second) AS D FROM shipslog", s => TimeSpan.FromSeconds(s.Time));
            var samples = new[]
            {
                new Sample { Time = 0, FuelMix = 10 },
                new Sample { Time = 1, FuelMix = null },
                new Sample { Time = 2, FuelMix = 12 },
                new Sample { Time = 3, FuelMix = 13 },
            };

            // Act
            var row = query.Evaluate(samples).Single();

            // Assert
            Assert.AreEqual(1.0, row["D"]);
        }

        [TestMethod]
        public void DerivativeOfFewerThanTwoTimesIsNull()
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>("SELECT derivative(FuelMix, 1 second) AS D FROM shipslog", s => TimeSpan.FromSeconds(s.Time));
            var oneValue = new[] { new Sample { Time = 0, FuelMix = 10 }, new Sample { Time = 1, FuelMix = null } };
            var oneTime = new[] { new Sample { Time = 1, FuelMix = 10 }, new Sample { Time = 1, FuelMix = 12 } };

            // Act
            var oneValueRow = query.Evaluate(oneValue).Single();
            var oneTimeRow = query.Evaluate(oneTime).Single();

            // Assert
            Assert.IsNull(oneValueRow["D"]);
            Assert.IsNull(oneTimeRow["D"]);
        }

        [TestMethod]
        public void DerivativeOfTextThatIsNotANumberThrowsFormatException()
        {
            // Act & Assert
            Assert.ThrowsExactly<FormatException>(() => Run("SELECT derivative(Note, 1 second) FROM shipslog"));
        }

        [TestMethod]
        public void DerivativePerFacet()
        {
            // Act
            var rows = Run("SELECT derivative(DriveSpin, 1 second) AS D FROM shipslog FACET DriveStage");

            // Assert
            CollectionAssert.AreEqual(new object[] { 2, 0, 3, 1, 4 }, Column(rows, "DriveStage"));
            CollectionAssert.AreEqual(new object[] { 2800.0, 0.0, -9600.0, null, null }, Column(rows, "D"));
        }

        [TestMethod]
        public void CompareWithDerivative()
        {
            // Act
            var rows = Run("SELECT derivative(DriveSpin, 1 second) AS D FROM shipslog SINCE 2 UNTIL 3 COMPARE WITH 2 seconds ago");

            // Assert
            CollectionAssert.AreEqual(new object[] { "current", "previous" }, Column(rows, "Comparison"));
            CollectionAssert.AreEqual(new object[] { -9600.0, 3300.0 }, Column(rows, "D"));
        }

        [TestMethod]
        public void MathInsideAggregates()
        {
            // Act
            var row = Run("SELECT average(DriveSpin / 1000.0) AS K, max(PlasmaPressure * 2) AS M FROM shipslog").Single();

            // Assert
            Assert.AreEqual(3.975, (double)row["K"], 1e-12);
            Assert.AreEqual(202.6, row["M"]);
        }

        [TestMethod]
        public void CastWorksInAggregatesWhereAndFacet()
        {
            // Arrange
            const string Nrql = "SELECT sum(CAST(DriveStage AS BIGINT)) AS S, max(CAST(DriveSpin AS VARCHAR)) FROM shipslog WHERE CAST(DriveSpin AS FLOAT) > 1000 FACET CAST(DriveSpin / 3000.0 AS INT) AS Q";

            // Act
            var rows = Run(Nrql);
            var rewritten = TimeSeriesSyntaxTree.Parse(Nrql).Rewrite();

            // Assert
            CollectionAssert.AreEqual(new object[] { 9.0, 5.0, 1.0 }, Column(rows, "S"));
            CollectionAssert.AreEqual(new object[] { "5600", "7900", "2500" }, Column(rows, "max(CAST(DriveSpin AS VARCHAR))"));
            CollectionAssert.AreEqual(new object[] { 1, 2, 0 }, Column(rows, "Q"));
            Assert.AreEqual("sum(CAST(DriveStage AS BIGINT))", rewritten.Select[0].Aggregates.Single().ToSql());
            Assert.AreEqual("CAST(DriveSpin AS FLOAT) > 1000", rewritten.Where.ToSql());
            Assert.AreEqual("CAST(DriveSpin / 3000.0 AS INT)", rewritten.Facets[0].Expression.ToSql());
        }

        [TestMethod]
        public void AggregateArithmeticUsesOnlyPairedSamples()
        {
            // Arrange
            var source = new[] { Row(1d, .5), Row(1.5, 1d), Row(100d, null), Row(null, 200d) };
            var query = new TimeSeriesQuery<IDictionary<string, object>>(
                "SELECT count(Measured - Ordered) AS N, average(Measured - Ordered) AS Mean, percentile(Measured - Ordered, 90) AS P90 FROM shipslog",
                _ => TimeSpan.Zero);

            // Act
            var result = query.Evaluate(source).Single();

            // Assert
            Assert.AreEqual(2, result["N"]);
            Assert.AreEqual(.5, result["Mean"]);
            Assert.AreEqual(.5, result["P90"]);
        }

        [TestMethod]
        public void MathBetweenAggregates()
        {
            // Act
            var row = Run("SELECT max(DriveSpin) - min(DriveSpin) AS Spread, (max(PlasmaPressure) + min(PlasmaPressure)) / 2 AS Mid FROM shipslog").Single();

            // Assert
            Assert.AreEqual(7050.0, row["Spread"]);
            Assert.AreEqual((101.3 + 29.9) / 2, (double)row["Mid"], 1e-12);
        }

        [TestMethod]
        public void MathBetweenAggregatesIsNullWhenAnAggregateIs()
        {
            // Act
            var rows = Run("SELECT max(PlasmaPressure) - min(PlasmaPressure) AS D FROM shipslog WHERE Quantum = TRUE TIMESERIES 1 second");

            // Assert
            CollectionAssert.AreEqual(new object[] { null, 0.0, 0.0, 0.0 }, Column(rows, "D"));
        }

        [TestMethod]
        public void CompareWith()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, max(DriveSpin) AS TopSpin FROM shipslog SINCE 2 UNTIL 4 COMPARE WITH 2 seconds ago");

            // Assert
            Assert.HasCount(2, rows);
            Assert.AreEqual("current", rows[0]["Comparison"]);
            Assert.AreEqual(7900, rows[0]["TopSpin"]);
            Assert.AreEqual("previous", rows[1]["Comparison"]);
            Assert.AreEqual(6200, rows[1]["TopSpin"]);
        }

        [TestMethod]
        public void CompareWithCountsABoundaryItemOnce()
        {
            // Act
            var rows = Run("SELECT count(*) AS N, min(Id) AS FirstId FROM shipslog SINCE 1 second ago COMPARE WITH 1 second ago");

            // Assert
            // newest is 3.5 s: current (2.5 s, 3.5 s] holds ids 7 and 8, previous (1.5 s, 2.5 s] holds ids 5 and 6
            CollectionAssert.AreEqual(new object[] { 2, 2 }, Column(rows, "N"));
            CollectionAssert.AreEqual(new object[] { 7, 5 }, Column(rows, "FirstId"));
        }

        [TestMethod]
        public void CompareWithTimeseries()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog SINCE 2 UNTIL 4 TIMESERIES 1 second COMPARE WITH 2 seconds");

            // Assert
            CollectionAssert.AreEqual(new object[] { "current", "current", "previous", "previous" }, Column(rows, "Comparison"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.Zero, TimeSpan.FromSeconds(1) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 7900, 5600, 2500, 6200 }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void FacetsRankByTheFirstAggregate()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog FACET DriveStage");

            // Assert
            CollectionAssert.AreEqual(new object[] { 3, 2, 4, 1, 0 }, Column(rows, "DriveStage"));
        }

        [TestMethod]
        public void LimitKeepsTopFacetsAcrossTheTimeseries()
        {
            // Act
            var rows = Run("SELECT max(DriveSpin) AS TopSpin FROM shipslog FACET DriveStage LIMIT 2 TIMESERIES 2 seconds");

            // Assert
            CollectionAssert.AreEqual(new object[] { 3, 2, 3, 2 }, Column(rows, "DriveStage"));
            CollectionAssert.AreEqual(new object[] { null, 6200, 7900, null }, Column(rows, "TopSpin"));
        }

        [TestMethod]
        public void FacetOnAnExpression()
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog FACET DriveSpin > 5000");

            // Assert
            Assert.AreEqual(3, rows.Single(r => (bool)r["DriveSpin > 5000"])["N"]);
        }

        [TestMethod]
        public void SelectWithoutAggregatesReturnsRowsInTimeOrder()
        {
            // Arrange
            var shuffled = GetSamples().OrderByDescending(s => s.Id).ToList();
            var query = new TimeSeriesQuery<Sample>("SELECT Id, PlasmaPressure * 2 AS DoublePlasmaPressure FROM shipslog WHERE Quantum = TRUE", s => TimeSpan.FromSeconds(s.Time));

            // Act
            var rows = query.Evaluate(shuffled);

            // Assert
            CollectionAssert.AreEqual(new object[] { 4, 5, 7 }, Column(rows, "Id"));
            CollectionAssert.AreEqual(new object[] { 197.4, 202.6, 184.0 }, Column(rows, "DoublePlasmaPressure"));
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3) }, Column(rows, "Time"));
        }

        [TestMethod]
        public void LimitWithoutAggregatesKeepsTheFirstRows()
        {
            // Act
            var rows = Run("SELECT Id FROM shipslog LIMIT 2");

            // Assert
            CollectionAssert.AreEqual(new object[] { 1, 2 }, Column(rows, "Id"));
        }

        [TestMethod]
        public void BucketsHandleBoundariesOutliersMissingValuesAndCulture()
        {
            // Arrange
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            try
            {
                var bucket = FacetExpression.Compile<IDictionary<string, object>>("buckets(Measured, 3, 15)");
                var oneBucket = FacetExpression.Compile<IDictionary<string, object>>("buckets(Measured, 10, 1)");
                var tiny = FacetExpression.Compile<IDictionary<string, object>>("buckets(Measured, 1e-27, 1000)");
                var huge = FacetExpression.Compile<IDictionary<string, object>>("buckets(Measured, 1e308, 10)");

                // Act
                var negative = bucket(Row(-1d, null));
                var zero = bucket(Row(0d, null));
                var firstBoundary = bucket(Row(.2, null));
                var innerBoundary = bucket(Row(.6, null));
                var belowInnerBoundary = bucket(Row(Math.BitDecrement(.6), null));
                var lastBoundary = bucket(Row(2.8, null));
                var outlier = bucket(Row(30d, null));
                var missing = bucket(Row(null, null));
                var notANumber = bucket(Row(double.NaN, null));
                var infinity = bucket(Row(double.PositiveInfinity, null));
                var allValues = oneBucket(Row(100, null));
                var tinyZero = tiny(Row(0d, null));
                var tinyWidth = tiny(Row(1e-27, null));
                var hugeZero = huge(Row(0d, null));
                var hugeCeiling = huge(Row(1e308, null));

                // Assert
                Assert.AreEqual("< 0.2", negative);
                Assert.AreEqual("< 0.2", zero);
                Assert.AreEqual("0.2 - < 0.4", firstBoundary);
                Assert.AreEqual("0.6 - < 0.8", innerBoundary);
                Assert.AreEqual("0.4 - < 0.6", belowInnerBoundary);
                Assert.AreEqual(">= 2.8", lastBoundary);
                Assert.AreEqual(">= 2.8", outlier);
                Assert.IsNull(missing);
                Assert.IsNull(notANumber);
                Assert.IsNull(infinity);
                Assert.AreEqual("All values", allValues);
                Assert.AreNotEqual(tinyZero, tinyWidth);
                Assert.AreNotEqual(hugeZero, hugeCeiling);

                // Act & Assert
                Assert.ThrowsExactly<SqlException>(() => bucket(Row("0.6", null)));
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        [TestMethod]
        public void MultipleBucketsGroupWithTimeseriesAndCompileTheRewrittenValue()
        {
            // Arrange
            var source = new[] { Row(1000d, .2), Row(1200d, .3), Row(1600d, .7) };
            var query = new TimeSeriesQuery<IDictionary<string, object>>(
                "SELECT count(*) AS N FROM shipslog FACET buckets(Measured, 8000, 16), buckets(Ordered, 2, 4) TIMESERIES 1 second",
                row => TimeSpan.FromSeconds((double)row["Measured"] == 1600 ? 1 : 0));
            var rewritten = FacetExpression.Compile<IDictionary<string, object>>("buckets(Converted, 4, 4)", Rename("Converted", "Measured - Ordered"));

            // Act
            var result = query.Evaluate(source);
            var rewrittenBucket = rewritten(Row(2d, .5));

            // Assert
            Assert.HasCount(4, result);
            Assert.AreEqual(3, result.Sum(row => (int)row["N"]));
            Assert.AreEqual(2, result.Single(row => (string)row["buckets(Measured, 8000, 16)"] == "1000 - < 1500" && (TimeSpan)row["BeginTime"] == TimeSpan.Zero)["N"]);
            Assert.AreEqual("1 - < 2", rewrittenBucket);
        }

        [TestMethod]
        public void CasesUseOrderedPredicatesAndExposeAxisLabelsAndAliases()
        {
            // Arrange
            const string expression = "cases(Measured < 1500 AS '1000', Measured >= 1500 AND Measured < 2500 AS '2000', Measured >= 2500 AS '3000') AS [Drive axis]";
            var facet = FacetExpression.Compile<IDictionary<string, object>>(expression);
            var query = new TimeSeriesQuery<IDictionary<string, object>>("SELECT count(*) AS N FROM shipslog FACET " + expression, _ => TimeSpan.Zero);
            var source = new[] { Row(1000d, null), Row(2000d, null) };
            var overlapping = FacetExpression.Compile<IDictionary<string, object>>("cases(Measured > 0 AS 'Mercer', Measured > 1 AS 'Grayson')");
            var expectedLabels = new[] { "1000", "2000", "3000" };

            // Act
            var negative = facet(Row(-1d, null));
            var belowBoundary = facet(Row(Math.BitDecrement(1500d), null));
            var lowerBoundary = facet(Row(1500d, null));
            var upperBoundary = facet(Row(2500d, null));
            var missing = facet(Row(null, null));
            var name = FacetExpression.Name(expression);
            var labels = FacetExpression.Labels(expression).ToArray();
            var rows = query.Evaluate(source);
            var firstMatch = overlapping(Row(2d, null));

            // Assert
            Assert.AreEqual("1000", negative);
            Assert.AreEqual("1000", belowBoundary);
            Assert.AreEqual("2000", lowerBoundary);
            Assert.AreEqual("3000", upperBoundary);
            Assert.IsNull(missing);
            Assert.AreEqual("Drive axis", name);
            CollectionAssert.AreEqual(expectedLabels, labels);
            Assert.AreEqual(2, rows.Sum(row => (int)row["N"]));
            Assert.IsTrue(rows.All(row => row.ContainsKey("Drive axis")));
            Assert.AreEqual("Mercer", firstMatch);

            // Act & Assert
            Assert.ThrowsExactly<SqlException>(() => FacetExpression.Compile<IDictionary<string, object>>("cases(Measured > 0)"));
        }

        [TestMethod]
        public void LabelsNeedNoCompiling()
        {
            // Arrange
            var expectedCases = new[] { "Mercer's", "Grayson" };

            // Act
            var plasmaAxis = FacetExpression.Labels("buckets(convert(PlasmaPressure, 'kPa'), 3, 15) AS [Plasma axis]");
            var cases = FacetExpression.Labels("cases(DriveStage = 1 AS 'Mercer''s', DriveStage = 2 AS 'Grayson', DriveStage = 3 AS 'Mercer''s')").ToArray();
            var fieldLabels = FacetExpression.Labels("[DriveStage]");
            var fieldName = FacetExpression.Name("[DriveStage]");

            // Assert
            Assert.HasCount(15, plasmaAxis);
            Assert.AreEqual("< 0.2", plasmaAxis[0]);
            Assert.AreEqual("0.2 - < 0.4", plasmaAxis[1]);
            Assert.AreEqual(">= 2.8", plasmaAxis[14]);
            CollectionAssert.AreEqual(expectedCases, cases);
            Assert.IsNull(fieldLabels);
            Assert.AreEqual("DriveStage", fieldName);
        }

        [TestMethod]
        [DataRow("buckets(Measured, 0, 10)")]
        [DataRow("buckets(Measured, -1, 10)")]
        [DataRow("buckets(Measured, NaN, 10)")]
        [DataRow("buckets(Measured, 1e309, 10)")]
        [DataRow("buckets(Measured, 10, 0)")]
        [DataRow("buckets(Measured, 10, 1.5)")]
        [DataRow("buckets(Measured, 10, 1001)")]
        [DataRow("buckets(Measured, 10)")]
        [DataRow("buckets(Measured, 10, 2) + 1")]
        public void InvalidBucketDefinitionsFailBeforeEvaluation(string expression)
        {
            // Act & Assert
            Assert.ThrowsExactly<SqlException>(() => FacetExpression.Compile<IDictionary<string, object>>(expression));
        }

        [TestMethod]
        [DataRow("DriveStage", "DriveStage")]
        [DataRow("[DriveStage]", "DriveStage")]
        [DataRow("DriveSpin > 5000", "DriveSpin > 5000")]
        [DataRow("twice(DriveStage)", "twice(DriveStage)")]
        [DataRow("buckets(DriveSpin, 8000, 2) AS spin", "spin")]
        [DataRow("buckets(DriveSpin, 8000, 2) AS [Spin axis]", "Spin axis")]
        [DataRow("cases(DriveSpin < 1 AS 'a', DriveSpin >= 1 AS 'b')", "cases(DriveSpin < 1 AS 'a', DriveSpin >= 1 AS 'b')")]
        [DataRow("cases(DriveSpin < 1 AS 'a', DriveSpin >= 1 AS 'b') AS Band", "Band")]
        public void FacetNamesAreTheirAliasOrText(string expression, string name)
        {
            // Act
            var result = FacetExpression.Name(expression);

            // Assert
            Assert.AreEqual(name, result);
        }

        [TestMethod]
        [DataRow("DriveStage AS Stage", "Stage")]
        [DataRow("[DriveStage] AS [Drive stage]", "Drive stage")]
        [DataRow("DriveSpin > 5000 AS Fast", "Fast")]
        public void AnyFacetCanHaveAnAlias(string facet, string name)
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog FACET " + facet);

            // Assert
            Assert.AreEqual(name, FacetExpression.Name(facet));
            Assert.AreEqual(8, rows.Sum(r => (int)r["N"]));
            Assert.IsTrue(rows.All(r => r.Count == 2 && r.ContainsKey(name)));
        }

        [TestMethod]
        public void ExtensionMethodEvaluatesLikeTheQueryClass()
        {
            // Arrange
            const string Nrql = "SELECT count(*) AS Samples FROM shipslog TIMESERIES 1 second";
            var samples = GetSamples();

            // Act
            var result = samples.TimeSeriesQuery(Nrql, s => TimeSpan.FromSeconds(s.Time));

            // Assert
            CollectionAssert.AreEqual(Column(Run(Nrql), "Samples"), Column(result, "Samples"));
        }

        [TestMethod]
        public void FunctionsCompileInWhereFacetAndAggregates()
        {
            // Arrange
            var functions = new ISqlFunction[]
            {
                new TestFunction("twice", arguments => Expression.Multiply(Expression.Convert(arguments[0].Expression, typeof(double)), Expression.Constant(2.0))),
            };

            // Act
            var result = GetSamples().TimeSeriesQuery(
                "SELECT max(twice(DriveSpin)) AS TopSpin FROM shipslog WHERE twice(DriveStage) > 2 FACET twice(DriveStage) LIMIT 1",
                s => TimeSpan.FromSeconds(s.Time),
                null,
                functions);

            // Assert
            var row = result.Single();
            Assert.AreEqual(6.0, row["twice(DriveStage)"]);
            Assert.AreEqual(15800.0, row["TopSpin"]);
        }

        [TestMethod]
        public void CancellingStopsTheQueryWhileItReadsSamples()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            var query = new TimeSeriesQuery<Sample>("SELECT average(DriveSpin) FROM shipslog", s => TimeSpan.FromSeconds(s.Time));
            var samples = CancelOnRead(GetSamples(), 2, cancellation);

            // Act
            var exception = Assert.ThrowsExactly<OperationCanceledException>(() => query.Evaluate(samples, cancellation.Token));

            // Assert
            Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        }

        [TestMethod]
        [Timeout(10000)]
        public void TimeoutStopsARunawayBucketCount()
        {
            // Arrange
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var query = new TimeSeriesQuery<int>("SELECT count(*) AS Samples FROM shipslog TIMESERIES 3 seconds", days => TimeSpan.FromDays(days));
            var source = new[] { 0, 30 };

            // Act
            var exception = Assert.ThrowsExactly<OperationCanceledException>(() => query.Evaluate(source, timeout.Token));

            // Assert
            Assert.AreEqual(timeout.Token, exception.CancellationToken);
        }

        [TestMethod]
        public void TimeSeriesQueryExtensionStopsOnACancelledToken()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            // Act
            var exception = Assert.ThrowsExactly<OperationCanceledException>(() => GetSamples().TimeSeriesQuery("SELECT count(*) FROM shipslog", s => TimeSpan.FromSeconds(s.Time), null, null, cancellation.Token));

            // Assert
            Assert.AreEqual(cancellation.Token, exception.CancellationToken);
        }

        [TestMethod]
        [DataRow("SELECT rpm * 2 + gear AS A, map / 10 AS B FROM log WHERE RPM > 1000 AND Map >= 30", "Time=00:00:02, A=12003, B=9; Time=00:00:03, A=15003, B=10")]
        [DataRow("SELECT Gear FROM log WHERE Knock", "Time=00:00:02, Gear=3")]
        [DataRow("SELECT Gear FROM log WHERE NOT Vtec AND Gear < 3", "Time=00:00:00, Gear=1; Time=00:00:01, Gear=2")]
        [DataRow("SELECT count(*), count(Map), average(Map), sum(Map), min(Map), max(Map), sum(Gear), max(Rpm) - min(Rpm) AS Spread, count(Knock) FROM log", "count(*)=4, count(Map)=3, average(Map)=73.33333333333333, sum(Map)=220, min(Map)=30, max(Map)=100, sum(Gear)=9, Spread=6700, count(Knock)=3")]
        [DataRow("SELECT max(Offset), latest(Knock), uniqueCount(Vtec) FROM log", "max(Offset)=00:00:03, latest(Knock)=False, uniqueCount(Vtec)=2")]
        [DataRow("SELECT average(Rpm) FROM log FACET Vtec, Knock", "Vtec=True, Knock=False, average(Rpm)=7500; Vtec=True, Knock=True, average(Rpm)=6000; Vtec=False, Knock=False, average(Rpm)=3000; Vtec=False, Knock=, average(Rpm)=800")]
        [DataRow("SELECT count(*) FROM log FACET buckets(Rpm, 8000, 4) AS R, buckets(Map, 100, 2) AS M", "R=>= 6000, M=>= 50, count(*)=2; R=< 2000, M=< 50, count(*)=1; R=2000 - < 4000, M=, count(*)=1")]
        [DataRow("SELECT count(*) FROM log FACET cases(Rpm < 4000 AS 'low', Rpm >= 4000 AS 'high') AS Band, cases(Knock AS 'knock', NOT Knock AS 'clean') AS Knocked", "Band=low, Knocked=, count(*)=1; Band=low, Knocked=clean, count(*)=1; Band=high, Knocked=knock, count(*)=1; Band=high, Knocked=clean, count(*)=1")]
        public void TypedMembersBindByNameInEveryClause(string nrql, string expected)
        {
            // Act
            var rows = new TimeSeriesQuery<Frame>(nrql, f => f.Offset).Evaluate(Frames());

            // Assert
            Assert.AreEqual(expected, string.Join("; ", rows.Select(r => string.Join(", ", r.Select(c => c.Key + "=" + Convert.ToString(c.Value, CultureInfo.InvariantCulture))))));
        }

        [TestMethod]
        public void InheritedAndExplicitInterfaceMembersBind()
        {
            // Act
            var inherited = new TimeSeriesQuery<IFrame>("SELECT max(Offset), max(Rpm) FROM log FACET Rpm > 5000 AS Late", f => f.Offset).Evaluate(Frames());
            var hidden = new TimeSeriesQuery<Frame>("SELECT Hidden FROM log WHERE Hidden > 3000", f => f.Offset).Evaluate(Frames());

            // Assert
            Assert.AreEqual("True/00:00:03/7500, False/00:00:01/3000", string.Join(", ", inherited.Select(r => r["Late"] + "/" + r["max(Offset)"] + "/" + r["max(Rpm)"])));
            Assert.AreEqual(3750.0, hidden.Single()["Hidden"]);
        }

        [TestMethod]
        public void TypedOperatorsReadMembersUnboxed()
        {
            // Arrange
            var filtered = TimeSeriesSyntaxTree.Parse("SELECT count(*) FROM log WHERE Rpm * 2 > Gear AND Vtec AND Map >= 30 FACET cases(Rpm < 4000 AS 'low', Rpm >= 4000 AS 'high') AS Band").Compile<Frame>();
            var selected = TimeSeriesSyntaxTree.Parse("SELECT Rpm FROM log").Compile<Frame>();
            var boxing = new Boxing();
            var boxed = new Boxing();

            // Act
            boxing.Visit(filtered.Expression);
            boxed.Visit(selected.Expression);

            // Assert
            Assert.IsEmpty(boxing.Members);
            Assert.AreEqual("Rpm", string.Join(", ", boxed.Members));
        }

        [TestMethod]
        public void TypedAggregatesReadMembersUnboxed()
        {
            // Arrange
            var query = TimeSeriesSyntaxTree.Parse("SELECT max(Rpm), min(Map), sum(Gear), average(Map), stddev(Rpm), median(Map), percentile(Rpm, 90), uniqueCount(Gear), count(Map) FROM log").Compile<Frame>();
            var boxing = new Boxing();

            // Act
            boxing.Visit(query.Expression);

            // Assert
            Assert.IsEmpty(boxing.Members);
        }

        [TestMethod]
        [DataRow("SINCE 1 second ago", 2)]
        [DataRow("SINCE 0 seconds ago", 0)]
        [DataRow("SINCE 2.5", 3)]
        [DataRow("UNTIL 1 second ago", 6)]
        [DataRow("UNTIL 0 seconds ago", 8)]
        [DataRow("UNTIL 2.5", 5)]
        [DataRow("SINCE 1 second ago UNTIL 0.5 seconds ago", 1)]
        public void AWindowHoldsTheItemAtItsSinceButNotTheItemAtItsUntil(string window, int count)
        {
            // Act
            var row = Run("SELECT count(*) AS N FROM shipslog " + window).Single();

            // Assert
            Assert.AreEqual(count, row["N"]);
        }

        [TestMethod]
        public void BucketsOfAnAgoWindowCountEachItemTheyCover()
        {
            // Act
            var rows = Run("SELECT count(*) AS N FROM shipslog SINCE 1 second ago TIMESERIES 500 ms");

            // Assert
            CollectionAssert.AreEqual(new object[] { TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(3) }, Column(rows, "BeginTime"));
            CollectionAssert.AreEqual(new object[] { 1, 1 }, Column(rows, "N"));
        }

        [TestMethod]
        public void RateOverNoTimeIsNullAndOtherwiseOverTheSpanOfTheData()
        {
            // Arrange
            const string Nrql = "SELECT rate(count(*), 1 second) AS R FROM shipslog";
            var query = new TimeSeriesQuery<Sample>(Nrql, s => TimeSpan.FromSeconds(s.Time));
            var oneTime = new TimeSeriesQuery<Sample>(Nrql, s => TimeSpan.FromSeconds(2));

            // Act
            var single = query.Evaluate(GetSamples().Take(1)).Single()["R"];
            var shared = oneTime.Evaluate(GetSamples()).Single()["R"];
            var newest = Run(Nrql + " SINCE 3.5").Single()["R"];
            var all = query.Evaluate(GetSamples()).Single()["R"];

            // Assert
            Assert.IsNull(single);
            Assert.IsNull(shared);
            Assert.IsNull(newest);
            Assert.AreEqual(8 / 3.5, all);
        }

        [TestMethod]
        public void ANumberIsTrueWhenItIsNotZero()
        {
            // Act
            var row = Run("SELECT count(*) AS N FROM shipslog WHERE DriveStage").Single();
            var moving = Run("SELECT count(*) AS N FROM shipslog FACET cases(DriveStage AS 'moving') AS F").Single(r => (string)r["F"] == "moving");
            var core = GetSamples().Query("SELECT * FROM this WHERE DriveStage").Count();

            // Assert
            Assert.AreEqual(6, row["N"]);
            Assert.AreEqual(6, moving["N"]);
            Assert.AreEqual(core, row["N"]);
        }

        [TestMethod]
        [DataRow("SELECT count(*) + DriveSpin FROM shipslog", "DriveSpin")]
        [DataRow("SELECT max(DriveSpin) / DriveStage FROM shipslog FACET DriveStage", "DriveStage")]
        public void PlainColumnsInAnAggregateExpressionAreSqlExceptions(string nrql, string name)
        {
            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));

            // Assert
            Assert.AreEqual("Arithmetic with aggregates can't use '" + name + "' because it isn't an aggregate.", e.Message);
            Assert.AreEqual(SqlErrorKind.Semantic, e.Kind);
            Assert.AreEqual(nrql.IndexOf(name + " FROM", StringComparison.Ordinal), e.Start);
            Assert.AreEqual(name.Length, e.Length);
            Assert.AreEqual(e.Message, TimeSeriesSyntaxTree.Parse(nrql).Error.Message);
        }

        [TestMethod]
        [DataRow("SELECT sum(Note) AS V FROM shipslog", 20.0)]
        [DataRow("SELECT median(Note) AS V FROM shipslog", 10.0)]
        [DataRow("SELECT stddev(Note) AS V FROM shipslog", 3.5355339059327378)]
        [DataRow("SELECT percentile(Note, 25) AS V FROM shipslog", 8.75)]
        [DataRow("SELECT derivative(Note, 1 second) AS V FROM shipslog", -5.0)]
        [DataRow("SELECT max(DriveSpin) - average(Note) AS V FROM shipslog", 90.0)]
        public void NumericAggregatesOfTextConvertNumbersAndThrowOnOtherText(string nrql, double expected)
        {
            // Arrange
            var query = new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time));
            var numbers = new[] { new Sample { Time = 0, DriveSpin = 100, Note = "12.5" }, new Sample { Time = 1, DriveSpin = 100, Note = "7.5" } };

            // Act
            var row = query.Evaluate(numbers).Single();

            // Assert
            Assert.AreEqual(expected, (double)row["V"], 1e-12);
            Assert.ThrowsExactly<FormatException>(() => query.Evaluate(GetSamples()));
        }

        [TestMethod]
        public void NumericAggregatesTakeFlagsButNotTimes()
        {
            // Act
            var span = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Frame>("SELECT average(Offset) FROM log", f => f.Offset));
            var date = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<DateTime>("SELECT percentile(Date, 50) FROM log", d => TimeSpan.FromTicks(d.Ticks)));
            var flags = Run("SELECT sum(Quantum) AS Q FROM shipslog").Single();

            // Assert
            Assert.AreEqual("Arithmetic can't use TimeSpan values because they aren't numbers.", span.Message);
            Assert.AreEqual("Arithmetic can't use DateTime values because they aren't numbers.", date.Message);
            Assert.AreEqual(3.0, flags["Q"]);
        }

        [TestMethod]
        [DataRow("SELECT max(Session) AS M FROM log", "M=5")]
        [DataRow("SELECT max(Since) - min(Compare) AS M FROM log", "M=3")]
        public void ColumnsNamedLikeClausesWorkWhereNoClauseCanStart(string nrql, string expected)
        {
            // Arrange
            var source = new[]
            {
                new Dictionary<string, object> { ["Session"] = 1, ["Since"] = 3, ["Compare"] = 4 },
                new Dictionary<string, object> { ["Session"] = 5, ["Since"] = 7, ["Compare"] = 8 },
            };
            var query = new TimeSeriesQuery<Dictionary<string, object>>(nrql, d => TimeSpan.FromSeconds((int)d["Session"]));

            // Act
            var rows = query.Evaluate(source);

            // Assert
            Assert.AreEqual(expected, string.Join("; ", rows.Select(r => string.Join(", ", r.Select(c => c.Key + "=" + Convert.ToString(c.Value, CultureInfo.InvariantCulture))))));
        }

        [TestMethod]
        [DataRow("SELECT count(*)FROM shipslog", "count(*)", 8)]
        [DataRow("SELECT max(DriveSpin)FROM shipslog", "max(DriveSpin)", 7900)]
        public void FromCanFollowAParenthesis(string nrql, string column, int value)
        {
            // Act
            var row = Run(nrql).Single();

            // Assert
            Assert.AreEqual(value, row[column]);
        }

        [TestMethod]
        [DataRow("SELECT max(log.x) AS M FROM log", 52)]
        [DataRow("SELECT max([log.x]) AS M FROM log", 52)]
        [DataRow("SELECT max(engine.rpm) AS M FROM engine", 2000)]
        public void DottedKeysOfDictionaryRowsAreReadWhole(string nrql, int expected)
        {
            // Arrange
            var rows = new[]
            {
                new Dictionary<string, object> { ["x"] = 1, ["log.x"] = 50, ["engine.rpm"] = 2000 },
                new Dictionary<string, object> { ["x"] = 1, ["log.x"] = 52, ["engine.rpm"] = 1000 },
            };
            var query = new TimeSeriesQuery<Dictionary<string, object>>(nrql, r => TimeSpan.Zero);

            // Act
            var row = query.Evaluate(rows).Single();

            // Assert
            Assert.AreEqual(expected, row["M"]);
        }

        [TestMethod]
        [DataRow("SELECT count(*) FROM shipslog FACET other.DriveStage", "other.DriveStage")]
        [DataRow("SELECT count(*) FROM shipslog WHERE other.DriveStage > 1", "other.DriveStage")]
        [DataRow("SELECT other.Id FROM shipslog", "other.Id")]
        [DataRow("SELECT percentile(other.Id, 5, 95) FROM shipslog", "other.Id")]
        public void UnknownQualifiersAreErrorsAtTheirText(string nrql, string text)
        {
            // Act
            var e = Assert.ThrowsExactly<SqlException>(() => new TimeSeriesQuery<Sample>(nrql, s => TimeSpan.FromSeconds(s.Time)));

            // Assert
            Assert.AreEqual(SqlErrorKind.UnknownName, e.Kind);
            Assert.AreEqual(nrql.IndexOf(text, StringComparison.Ordinal), e.Start);
            Assert.AreEqual(text.Length, e.Length);
        }

        private static List<Frame> Frames()
        {
            return
            [
                new Frame { Rpm = 800, Map = 30, Gear = 1, Vtec = false, Knock = null, Offset = TimeSpan.FromSeconds(0) },
                new Frame { Rpm = 3000, Map = null, Gear = 2, Vtec = false, Knock = false, Offset = TimeSpan.FromSeconds(1) },
                new Frame { Rpm = 6000, Map = 90, Gear = 3, Vtec = true, Knock = true, Offset = TimeSpan.FromSeconds(2) },
                new Frame { Rpm = 7500, Map = 100, Gear = 3, Vtec = true, Knock = false, Offset = TimeSpan.FromSeconds(3) },
            ];
        }

        private static IEnumerable<T> CancelOnRead<T>(IEnumerable<T> rows, int read, CancellationTokenSource cancellation)
        {
            foreach (var row in rows)
            {
                if (read-- == 0)
                {
                    cancellation.Cancel();
                }

                yield return row;
            }
        }

        private interface IStamped
        {
            TimeSpan Offset { get; }
        }

        private interface IFrame : IStamped
        {
            double Rpm { get; }
        }

        private interface IHidden
        {
            double Hidden { get; }
        }

        private sealed class Frame : IFrame, IHidden
        {
            public double Rpm { get; set; }

            public double? Map { get; set; }

            public int Gear { get; set; }

            public bool Vtec { get; set; }

            public bool? Knock { get; set; }

            public TimeSpan Offset { get; set; }

            double IHidden.Hidden => Rpm / 2;
        }

        private sealed class Boxing : ExpressionVisitor
        {
            internal List<string> Members { get; } = [];

            protected override Expression VisitUnary(UnaryExpression node)
            {
                if (node.NodeType == ExpressionType.Convert && node.Type == typeof(object) && node.Operand is MemberExpression member && member.Member.DeclaringType == typeof(Frame))
                {
                    Members.Add(member.Member.Name);
                }

                return base.VisitUnary(node);
            }
        }
    }
}
