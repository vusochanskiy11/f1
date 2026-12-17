# F1 Track Compare

Pick a Formula 1 circuit, choose up to five of its races since 1950, and compare them: finishing gaps, race
trace, lap pace, tyres and pit stops, sectors, and layout changes. No login; saved comparisons stay in the browser.

## Run it

Needs the .NET 10 SDK.

```
dotnet run --project src/F1Compare.Web
```

Open http://localhost:5039. The first start downloads the list of races (about ten seconds). A race's laps are
downloaded the first time it is compared and then kept in `src/F1Compare.Web/App_Data/f1compare.db`. That file is only a
cache: delete it at any time, and always after changing an entity class, because there are no migrations.

```
dotnet test
```

## Pages

| Route | Shows |
|---|---|
| `/tracks` | All 78 circuits, with search and sorting |
| `/tracks/{slug}` | Layouts through the years, and every race held there |
| `/compare?track=monza&years=2023,2024` | The comparison. Use `2020.5` to name a round when a circuit held two races in a season |

The API is under `/api` (`/tracks`, `/tracks/{slug}/races`, `/compare`, and `/sync`, which streams download progress as
server-sent events). Its OpenAPI 3.1 document is at `/openapi/v1.json`.

## Projects

- `F1Compare.Core`: models, gap and pace calculations, and the geometry that lines up old and new layouts.
- `F1Compare.Infrastructure`: SQLite store, Jolpica and OpenF1 clients, rate limiting, background downloads, circuit files.
- `F1Compare.Web`: Blazor pages (static server rendering), the API, and one script for charts and interaction.

## What the data covers

| Data | From | Source |
|---|---|---|
| Results and gaps | 1950 | Jolpica |
| Lap times | 1996 | Jolpica |
| Pit stops | 2011 | Jolpica |
| Tyres, sectors, safety cars | 2023 | OpenF1 |

Before 2023, slowed laps are estimated: the field's median lap was at least 18% slower than usual.
Neither source says where sectors start and end on the track, so sector times are listed beside the map, not drawn on it.

Jolpica allows 4 requests a second and 500 an hour, and a modern race takes about 14. It can also ask for a pause of
up to a minute, which the download screen shows.

## Credits

- Results and laps: [Jolpica F1](https://github.com/jolpica/jolpica-f1)
- Tyres, sectors, race control: [OpenF1](https://openf1.org)
- Track drawings: [julesr0y/f1-circuits-svg](https://github.com/julesr0y/f1-circuits-svg), CC BY 4.0
- Track lengths and altitudes: [bacinger/f1-circuits](https://github.com/bacinger/f1-circuits), MIT
- Typeface: [Archivo](https://github.com/Omnibus-Type/Archivo), SIL Open Font License

Licence texts sit next to the bundled files in `wwwroot`. This is an unofficial fan project, not associated with Formula 1 or the FIA.
