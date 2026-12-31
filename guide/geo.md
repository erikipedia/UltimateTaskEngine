# Places

The optional package `UltimateTaskEngine.Tasks.Geo` works with coordinates in tables. Register its tasks with `AddGeoTasks()`:

```csharp
services.AddUltimateTaskEngine(engine => engine.AddTableTasks().AddGeoTasks());
```

It only calculates. Nothing is looked up on the internet, so there are no addresses, roads or map pictures.

| Task | What it does |
| --- | --- |
| `geo.distance` | Adds the distance between two places in each row |
| `geo.nearest` | Adds the nearest row of another table, and how far away it is |
| `geo.convert` | Converts coordinates from one system to another, by EPSG code |
| `geo.to-geojson`, `geo.from-geojson` | Writes a table as GeoJSON, and reads the points in GeoJSON |
| `geo.to-kml` | Writes a table as KML, for map programs |

Except in `geo.convert`, coordinates are latitude and longitude in degrees, as GPS gives them (WGS 84). They come from columns with numbers, called `latitude` and `longitude` unless you say otherwise. A row without coordinates isn't an error; its result is null. A latitude of 120 is.

## Distances

This finds the nearest shop for each customer, up to 50 km away:

```json
{ "id": "nearest", "task": "geo.nearest", "input": { "fields": {
    "table": { "from": "customers" }, "places": { "from": "shops" },
    "placesAt": { "value": { "latitude": "lat", "longitude": "lon" } },
    "within": { "value": 50 }, "unit": { "value": "kilometers" } } } }
```

- The units are `meters`, `kilometers`, `miles`, `nauticalMiles` and `feet`.
- Distances go in a straight line over the surface, not along roads. The earth counts as round, so they can be up to 0.5% off.
- `geo.nearest` adds all columns of the place. One whose name is taken gets `nearest_` before it. A customer without a shop nearby gets nulls, or is left out with `onlyMatches`.
- `geo.distance` takes both places from the same row: `"from": { "value": { "latitude": "lat1", "longitude": "lon1" } }`, and `to` in the same way.

## Converting coordinates

```json
{ "id": "onGrid", "task": "geo.convert", "input": { "fields": {
    "table": { "from": "customers" }, "from": { "value": 4326 }, "to": { "value": 27700 },
    "x": { "value": "longitude" }, "y": { "value": "latitude" },
    "toX": { "value": "easting" }, "toY": { "value": "northing" } } } }
```

- Coordinate systems have an EPSG code. 4326 is latitude and longitude from GPS, 3857 is what most web maps use, and 27700 is the British National Grid.
- `x` is always the longitude or easting, and `y` the latitude or northing, whatever order the system itself has.
- **It's for maps and reports, not for surveying.** The result can be up to about 5 m off, when the two systems are based on different measurements of the earth. Often it's less than a centimeter.
- **About 4,000 systems can be used.** Each was compared with another program, and those that were further off are refused. That includes everything based on NAD27 and most of ED50, because converting those well needs files that aren't in the package. [NAD27](#nad27) below shows what you can do.
- A point far outside the area that a system is for is an error, if it can't be converted back to where it was.

## NAD27

NAD27 is the North American system from 1927. NAD83 replaced it in the 1980s, but older data still uses it, such as oil and gas records, utility files and USGS paper maps.

`geo.convert` refuses it on purpose. The shift between NAD27 and NAD83 is different from place to place, roughly 10 to 100 m in most of the United States, and no single formula gets it right everywhere. Converting it well takes grid files with the local shift, which this package doesn't have. A point that's 50 m off still looks fine on a map, so an error is better than a guess.

If you have NAD27 data:

- **To convert it once,** use a GIS program such as QGIS, and choose a conversion that uses grid files. Then work with the result here.
- **To convert it in a pipeline,** write [a task of your own](own-tasks.md) around a conversion that you trust:

```csharp
public sealed record Nad27Input(Table Table, string Latitude, string Longitude);

[TaskType("acme.nad27-to-nad83")]
public sealed class Nad27Task : ITask<Nad27Input, Table>
{
    public Task<Table> ExecuteAsync(Nad27Input input, TaskContext context, CancellationToken cancellationToken)
    {
        var (lat, lon) = (input.Table.IndexOf(input.Latitude), input.Table.IndexOf(input.Longitude));
        var rows = input.Table.Rows.Select(row =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = row.ToArray();
            if (row[lat] is double y && row[lon] is double x)
            {
                (copy[lat], copy[lon]) = MyConversion.ToNad83(y, x); // Your own code, or a library with the grid files.
            }

            return (IReadOnlyList<object?>)copy;
        });
        return Task.FromResult(new Table(input.Table.Columns, rows));
    }
}

// At startup:
engine.AddTask<Nad27Task>();
```

- `MyConversion` isn't part of this package. Test yours with points whose NAD83 position you know.
- Both columns must have the type `Double`. The example leaves other values as they are, without converting them.
- The result is latitude and longitude in NAD83, which is EPSG code 4269. `geo.convert` can take it from there, and the other `geo.` tasks can use it too.
- If your data is in a NAD27 grid, such as State Plane or UTM, your code has to turn it into latitude and longitude as well.

## Maps

`geo.to-geojson` and `geo.to-kml` give text, which `file.write-text` can save:

```json
{ "id": "map", "task": "geo.to-kml", "input": { "fields": {
    "table": { "from": "shops" }, "name": { "value": "city" }, "title": { "value": "Our shops" } } } }
```

- The other columns come along: as properties in GeoJSON, and as data of each place in KML. So leave out what others shouldn't see, with `table.select`.
- `description` names a column with a text for each place in KML. Map programs may show it as HTML, so don't use texts from people you don't trust.
- `geo.from-geojson` reads points only. A line or an area is an error, or left out with `skipOtherShapes`. Its `fields` work as in `table.from-json`; without them, every property becomes text.

[Back to the overview](../README.md)
