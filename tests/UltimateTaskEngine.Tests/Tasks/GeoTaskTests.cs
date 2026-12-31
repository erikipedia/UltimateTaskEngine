using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public class GeoTaskTests : IAsyncLifetime
{
    private static readonly GeoPoint A = new("lat1", "lon1");
    private static readonly GeoPoint B = new("lat2", "lon2");

    private readonly EngineFixture _fixture = new(engine => engine.AddGeoTasks());

    public Task InitializeAsync()
    {
        _fixture.Engine.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    [Theory]
    [InlineData(0, 0, 0, 0, 0)]
    [InlineData(0, 0, 1, 0, 111_195.08)] // One degree of a circle with a radius of 6371.0088 km.
    [InlineData(90, 0, -90, 0, 20_015_114.44)] // Half the way round.
    [InlineData(0, 0, 0, 180, 20_015_114.44)]
    [InlineData(0, 179.5, 0, -179.5, 111_195.08)] // Over the date line.
    [InlineData(36.12, -86.67, 33.94, -118.40, 2_886_448)] // Nashville to Los Angeles, the usual example: 2886.44 km at 6371 km.
    public async Task Distance_follows_the_surface(double lat1, double lon1, double lat2, double lon2, double meters)
    {
        var table = TaskRunner.NewTable("lat1:Double lon1:Double lat2:Double lon2:Double", [lat1, lon1, lat2, lon2]);

        var result = await Run<Table>("geo.distance", new GeoDistanceInput(table, A, B));

        Assert.Equal(meters, (double)result.Rows[0][4]!, meters > 1_000_000 ? 10.0 : 0.01);
    }

    [Theory]
    [InlineData(DistanceUnit.Kilometers, 111.195)]
    [InlineData(DistanceUnit.Miles, 69.093)]
    [InlineData(DistanceUnit.NauticalMiles, 60.041)]
    [InlineData(DistanceUnit.Feet, 364_813.254)]
    public async Task Distance_can_be_in_other_units(DistanceUnit unit, double expected)
    {
        var table = TaskRunner.NewTable("lat1:Double lon1:Double lat2:Integer lon2:Decimal", [0.0, 0.0, 1L, 0m]);

        var result = await Run<Table>("geo.distance", new GeoDistanceInput(table, A, B, "far", unit));

        Assert.Equal("far", result.Columns[4].Name);
        Assert.Equal(expected, (double)result.Rows[0][4]!, 0.001);
    }

    [Fact]
    public async Task Distance_is_null_without_both_places()
    {
        var table = TaskRunner.NewTable("lat1:Double lon1:Double lat2:Double lon2:Double", [1.0, 1.0, null, 1.0], [1.0, null, 1.0, 1.0]);

        var result = await Run<Table>("geo.distance", new GeoDistanceInput(table, A, B));

        Assert.All(result.Rows, r => Assert.Null(r[4]));
    }

    [Theory]
    [InlineData(91, 0, "column 'latitude' holds 91")]
    [InlineData(0, -181, "column 'longitude' holds -181")]
    [InlineData(double.NaN, 0, "column 'latitude' holds NaN")]
    public async Task Numbers_that_are_not_coordinates_are_errors(double latitude, double longitude, string message)
    {
        var table = TaskRunner.NewTable("latitude:Double longitude:Double", [0.0, 0.0], [latitude, longitude]);

        var error = await RunToError("geo.to-geojson", new ToGeoJsonInput(table));

        Assert.IsType<InvalidDataException>(error);
        Assert.Contains("row 2", error.Message, StringComparison.Ordinal);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coordinates_must_be_two_columns_with_numbers()
    {
        var table = TaskRunner.NewTable("latitude longitude:Double", ["1", 1.0]);

        var text = await RunToError("geo.to-geojson", new ToGeoJsonInput(table));
        var same = await RunToError("geo.to-geojson", new ToGeoJsonInput(table, new GeoPoint("longitude")));

        Assert.Contains("must be numbers, but column 'latitude' holds Text", text.Message, StringComparison.Ordinal);
        Assert.Contains("can't be both", same.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nearest_adds_the_place_and_its_distance()
    {
        var table = TaskRunner.NewTable("name latitude:Double longitude:Double", ["a", 0.0, 0.1], ["b", 0.0, 9.0], ["c", null, null]);
        var places = TaskRunner.NewTable("name lat:Double lon:Double", ["west", 0.0, 0.0], ["east", 0.0, 10.0], ["nowhere", null, null]);
        var input = new GeoNearestInput(table, places, PlacesAt: new GeoPoint("lat", "lon"), Unit: DistanceUnit.Kilometers);

        var all = await Run<Table>("geo.nearest", input);
        var close = await Run<Table>("geo.nearest", input with { Within = 50 });
        var matches = await Run<Table>("geo.nearest", input with { Within = 50, OnlyMatches = true });

        Assert.Equal(["name", "latitude", "longitude", "nearest_name", "lat", "lon", "distance"], all.Columns.Select(c => c.Name));
        Assert.Equal(["west", "east", null], all.Rows.Select(r => r[3]));
        Assert.Equal(11.12, (double)all.Rows[0][6]!, 0.01);
        Assert.Equal(["west", null, null], close.Rows.Select(r => r[3]));
        Assert.Null(close.Rows[1][6]);
        Assert.Equal("a", Assert.Single(matches.Rows)[0]);
    }

    [Fact]
    public async Task Nearest_works_without_places_and_refuses_a_negative_limit()
    {
        var table = TaskRunner.NewTable("latitude:Double longitude:Double", [0.0, 0.0]);
        var none = TaskRunner.NewTable("latitude:Double longitude:Double");

        var result = await Run<Table>("geo.nearest", new GeoNearestInput(table, none));
        var error = await RunToError("geo.nearest", new GeoNearestInput(table, none, Within: -1));

        Assert.Null(result.Rows[0][4]);
        Assert.IsType<ArgumentException>(error);
        Assert.Contains("'Latitude'", (await RunToError("geo.nearest", new GeoNearestInput(table, none, DistanceName: "Latitude"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tree_finds_the_same_places_as_looking_at_all_of_them()
    {
        var random = new Random(1);
        // Whole degrees make many places the same, or equally far. The poles and the date line are among them.
        var places = Enumerable.Range(0, 3000).Select(i => (Place: i % 2 == 0
            ? new Place(random.Next(-90, 91), random.Next(-180, 181))
            : new Place((random.NextDouble() * 180) - 90, (random.NextDouble() * 360) - 180), Row: i)).ToList();
        var tree = new PlaceTree(places);

        for (var i = 0; i < 1000; i++)
        {
            var here = i % 2 == 0
                ? new Place(random.Next(-90, 91), random.Next(-180, 181))
                : new Place((random.NextDouble() * 180) - 90, (random.NextDouble() * 360) - 180);
            var found = Earth.Distance(here, tree.Nearest(here)!.Value.Place);
            Assert.Equal(places.Min(p => Earth.Distance(here, p.Place)), found, 0.001);
        }
    }

    [Fact]
    public void Of_the_same_places_the_first_is_found()
    {
        var tree = new PlaceTree(Enumerable.Range(0, 100_000).Select(i => (new Place(1, 1), i)));

        Assert.Equal(0, tree.Nearest(new Place(2, 2))!.Value.Row);
    }

    [Fact]
    public void Conversions_agree_with_another_program()
    {
        // Made with PROJ 9.0: the code, the longitude and latitude in WGS 84, and the coordinates.
        using var reader = new StreamReader(typeof(GeoTaskTests).Assembly.GetManifestResourceStream("projected-points.csv")!);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(',').Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            var code = (int)parts[0];
            double[] there = [parts[1], parts[2]];
            double[] back = [parts[3], parts[4]];

            Assert.Null(new Projections(4326, code).Convert(there));
            Assert.Null(new Projections(code, 4326).Convert(back));

            // Degrees or meters, or feet, of which there are more.
            var near = Math.Abs(parts[3]) <= 180 && Math.Abs(parts[4]) <= 90 ? 0.0001 : 17;
            Assert.True(Math.Abs(there[0] - parts[3]) < near && Math.Abs(there[1] - parts[4]) < near, $"{line}: {there[0]}, {there[1]}");
            Assert.True(Math.Abs(back[0] - parts[1]) < 0.0002 && Math.Abs(back[1] - parts[2]) < 0.0001, $"{line}: {back[0]}, {back[1]}");
            count++;
        }

        Assert.Equal(174, count);
    }

    [Theory]
    // Worked examples from the EPSG guidance note 7-2, in the systems' own latitude and longitude.
    [InlineData(4277, 27700, 0.5, 50.5, 577274.99, 69740.50)]
    [InlineData(4289, 28992, 6, 53, 196105.283, 557057.739)]
    [InlineData(4258, 3035, 5, 50, 3962799.45, 2999718.85)]
    [InlineData(4326, 3857, -100.3333333, 24.381787, -11169055.58, 2800000.00)]
    [InlineData(4326, 32661, 44, 73, 3320416.75, 632668.43)]
    // The old observatory in Bern, where the Swiss grid starts.
    [InlineData(4150, 2056, 7.4395833, 46.9524056, 2600000, 1200000)]
    public void Conversions_agree_with_published_examples(int from, int to, double longitude, double latitude, double x, double y)
    {
        double[] point = [longitude, latitude];

        Assert.Null(new Projections(from, to).Convert(point));

        Assert.Equal(x, point[0], 0.05);
        Assert.Equal(y, point[1], 0.05);
    }

    [Fact]
    public void Every_accepted_code_exists()
    {
        Assert.Equal(4047, Projections.Codes.Count);
        Assert.All(Projections.Codes, code => Assert.NotNull(new Projections(4326, code)));
    }

    [Fact]
    public async Task Conversions_can_run_at_the_same_time()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(() =>
        {
            double[] point = [-2, 52.5];
            Assert.Null(new Projections(4326, i % 2 == 0 ? 27700 : 3857).Convert(point));
            return point[0];
        })));

        Assert.Equal(2, results.Distinct().Count());
    }

    [Fact]
    public async Task Convert_replaces_or_adds_columns()
    {
        var table = TaskRunner.NewTable("id lon:Double lat:Double x", ["a", 15.0, 0.0, "old"], ["b", null, 1.0, "old"]);

        var added = await Run<Table>("geo.convert", new GeoConvertInput(table, 4326, 32633, "lon", "lat", "X", "y"));
        var back = await Run<Table>("geo.convert", new GeoConvertInput(added, 32633, 4326, "x", "y", "lon", "lat"));

        Assert.Equal(["id", "lon", "lat", "x", "y"], added.Columns.Select(c => c.Name));
        Assert.Equal(ColumnType.Double, added.Columns[3].Type);
        Assert.Equal(500_000, (double)added.Rows[0][3]!, 0.001);
        Assert.Equal(0, (double)added.Rows[0][4]!, 0.001);
        Assert.Null(added.Rows[1][3]);
        Assert.Equal(15, (double)back.Rows[0][1]!, 0.0000001);
        Assert.Null(back.Rows[1][2]);
    }

    [Theory]
    [InlineData(4267)] // NAD27
    [InlineData(23030)] // ED50
    [InlineData(2065)] // The library mixes up its directions.
    [InlineData(1)]
    [InlineData(-5)]
    public async Task Codes_that_would_be_wrong_are_refused(int code)
    {
        var table = TaskRunner.NewTable("x:Double y:Double", [1.0, 1.0]);

        var error = await RunToError("geo.convert", new GeoConvertInput(table, 4326, code, "x", "y", "x", "y"));

        Assert.IsType<ArgumentException>(error);
        Assert.Contains($"EPSG:{code} can't be used", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4326, 3857, 0, 90)] // The pole isn't on this map.
    [InlineData(4326, 27700, 178, 0)] // The other side of the world.
    [InlineData(27700, 4326, 1e12, 1e12)]
    public async Task Points_outside_the_area_are_errors(int from, int to, double x, double y)
    {
        var table = TaskRunner.NewTable("x:Double y:Double", [null, null], [x, y]);

        var error = await RunToError("geo.convert", new GeoConvertInput(table, from, to, "x", "y", "x", "y"));

        Assert.IsType<InvalidDataException>(error);
        Assert.StartsWith("In row 2, ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeoJson_goes_out_and_comes_back()
    {
        var table = TaskRunner.NewTable(
            "id:Integer name latitude:Double longitude:Double", [1L, "Café \"<b>\"", 51.5, -0.125], [2L, null, null, null]);

        var json = await Run<string>("geo.to-geojson", new ToGeoJsonInput(table));
        var back = await Run<Table>("geo.from-geojson", new FromGeoJsonInput(json, [new JsonField("id", Type: ColumnType.Integer), new JsonField("name")]));

        var features = JsonDocument.Parse(json).RootElement.GetProperty("features");
        Assert.Equal("[-0.125,51.5]", features[0].GetProperty("geometry").GetProperty("coordinates").GetRawText());
        Assert.Equal(JsonValueKind.Null, features[1].GetProperty("geometry").ValueKind);
        Assert.Equal(TaskRunner.Lines(table), TaskRunner.Lines(back));
    }

    [Fact]
    public async Task GeoJson_without_fields_gives_every_property_as_text()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[4.5,52.25,10]},"properties":{"a":1}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[]},"properties":{"b":"x"}},
              {"type":"Feature","geometry":null,"properties":null}]}
            """;

        var result = await Run<Table>("geo.from-geojson", new FromGeoJsonInput(json, To: new GeoPoint("lat", "lon")));

        Assert.Equal(["a,b,lat,lon", "1,NULL,52.25,4.5", "NULL,x,NULL,NULL", "NULL,NULL,NULL,NULL"], TaskRunner.Lines(result));
    }

    [Fact]
    public async Task Other_shapes_are_an_error_or_left_out()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"LineString","coordinates":[[0,0],[1,1]]},"properties":{}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{}}]}
            """;

        var error = await RunToError("geo.from-geojson", new FromGeoJsonInput(json));
        var result = await Run<Table>("geo.from-geojson", new FromGeoJsonInput(json, SkipOtherShapes: true));

        Assert.Contains("feature 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("LineString", error.Message, StringComparison.Ordinal);
        Assert.Equal(["latitude,longitude", "2,1"], TaskRunner.Lines(result));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"type":"Point","coordinates":[1,2]}""")]
    [InlineData("""{"type":"FeatureCollection"}""")]
    [InlineData("""{"type":"FeatureCollection","features":[1]}""")]
    [InlineData("""{"type":"Feature","geometry":{"type":"Point","coordinates":[200,2]}}""")]
    [InlineData("""{"type":"Feature","geometry":{"type":"Point","coordinates":["1","2"]}}""")]
    [InlineData("""{"type":"Feature","geometry":{"type":"Point","coordinates":[1]}}""")]
    [InlineData("""{"type":"Feature","geometry":{"type":"Point"}}""")]
    [InlineData("""{"type":"Feature","geometry":"Point"}""")]
    [InlineData("""{"type":"Feature","crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:EPSG::3857"}},"geometry":null}""")]
    [InlineData("{")]
    public async Task Wrong_GeoJson_is_an_error(string json) =>
        Assert.IsAssignableFrom<InvalidDataException>(await RunToError("geo.from-geojson", new FromGeoJsonInput(json)));

    [Fact]
    public async Task Kml_has_a_placemark_per_row()
    {
        var table = TaskRunner.NewTable(
            "id:Integer name note latitude:Double longitude:Double", [1L, "A & B", "<b>x</b>", 51.5, -0.125], [2L, null, null, null, null]);

        var kml = XDocument.Parse(await Run<string>("geo.to-kml", new ToKmlInput(table, "name", Description: "note", Title: "Shops")));

        XNamespace ns = "http://www.opengis.net/kml/2.2";
        var document = kml.Root!.Element(ns + "Document")!;
        var marks = document.Elements(ns + "Placemark").ToList();
        Assert.Equal("Shops", document.Element(ns + "name")!.Value);
        Assert.Equal(["name", "description", "ExtendedData", "Point"], marks[0].Elements().Select(e => e.Name.LocalName));
        Assert.Equal("A & B", marks[0].Element(ns + "name")!.Value);
        Assert.Equal("<b>x</b>", marks[0].Element(ns + "description")!.Value);
        Assert.Equal("-0.125,51.5", marks[0].Element(ns + "Point")!.Value);
        Assert.Equal("id", marks[0].Descendants(ns + "Data").Single().Attribute("name")!.Value);
        Assert.Null(marks[1].Element(ns + "Point"));
    }

    [Fact]
    public async Task Kml_refuses_characters_that_xml_does_not_have()
    {
        var table = TaskRunner.NewTable("name latitude:Double longitude:Double", ["a\u0001", 1.0, 1.0]);

        var error = await RunToError("geo.to-kml", new ToKmlInput(table, "name"));

        Assert.IsType<InvalidDataException>(error);
        Assert.Contains("Row 1", error.Message, StringComparison.Ordinal);
    }

    private async Task<T> Run<T>(string taskType, object input) => (await _fixture.RunAsync(taskType, input)).GetOutput<T>();

    private async Task<Exception> RunToError(string taskType, object input)
    {
        var result = await _fixture.RunAsync(taskType, input);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }
}
