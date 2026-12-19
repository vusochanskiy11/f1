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

## F1 Track 3D (game)

A 3D racing game on the same circuits, in a separate app with its own database. Pick a track, a layout and a season:
the grid of 20 is that season's real starting order, bots take every empty seat, and a link or a room code
(like `MON-84K`) brings friends in. No sign-up; the nickname is kept in the browser.

### Run it

Two apps, started in two terminals:

```
dotnet run --project src/F1Game.Api
dotnet run --project src/F1Game.Web
```

Open http://localhost:5070. The API listens on http://localhost:5071 and keeps results in
`src/F1Game.Api/App_Data/f1game.db` (delete it at any time; there are no migrations).

Drive with the arrow keys or WASD, Space or Shift for DRS, R to reset onto the track, C to change camera, M to mute. A gamepad
works too. On a phone the game needs landscape: a wheel and pedals appear on screen, and Tilt steers with the phone
(use Flip if it steers the wrong way).

### How it is built

- `F1Game.Core`: track builder (turns a circuit drawing into a mesh spec with run-off, kerbs, barriers, grid and stands),
  car physics, bots, the race rules and the binary wire format.
- `F1Game.Infrastructure`: track library, grids from Jolpica, the SQLite results store, CSV and JSON export.
- `F1Game.Api`: REST under `/api`, the race socket at `/ws/rooms/{code}`, and a 60 Hz game loop. The server owns the race;
  the browser predicts its own car with the same physics in JavaScript and corrects itself from 30 snapshots a second.
- `F1Game.Web`: the pages (static server rendering) and the three.js client.

| Route | Shows |
|---|---|
| `/tracks`, `/tracks/{slug}` | Circuits, then layout, season, laps, physics and the starting grid |
| `/lobby/{code}` | Seats, ready, settings and the invite link |
| `/race/{raceId}` | The race |
| `/results/{raceId}` | Classification, lap times, CSV and JSON export, and a PNG photo-finish card |

A player who drops out is driven by a bot for 60 seconds and can rejoin with the same browser; after that the car retires.

### Deploy on Linux

`deploy/docker-compose.yml` runs both apps behind nginx on one origin, with the database on a volume:

```
cd deploy
PUBLIC_ORIGIN=https://f1.example.com HTTP_PORT=8080 docker compose up -d --build
```

`PUBLIC_ORIGIN` must be the address people open, because the race socket refuses other origins. Put TLS in front of
port 8080 (or add it to `deploy/nginx.conf`). Without Docker, publish both apps
(`dotnet publish -c Release -r linux-x64`), run them as services, and copy the `/api`, `/openapi` and `/ws` locations
from `deploy/nginx.conf`; the WebSocket headers there are required.

| Setting (environment variable) | App | Meaning |
|---|---|---|
| `Cors__Origins__0` | Api | Origin of the web app; also the only origin allowed to open a race socket |
| `DatabasePath` | Api | SQLite file, default `App_Data/f1game.db` |
| `Api__BaseUrl` | Web | Where the web server calls the API |
| `Api__PublicUrl` | Web | Where browsers call the API; empty means the same origin |
| `ASPNETCORE_HTTP_PORTS` | both | Listening port |

Rooms live in memory, so run one API instance.

### Limits

- Hills come from real terrain (a 90 m grid, smoothed) for the 40 venues in the GeoJSON set; the rest are flat.
  Where a lap crosses itself (Suzuka, the old Monza with the banking) one road goes over a bridge.
  `python tools/fetch_elevation.py` refreshes the heights. There is no pit lane.
- The race runs in the direction the drawing was made, which for a few circuits may be the wrong way round.
- Cars are shapes built in code, not licensed models; sounds are synthesised in the browser, not recordings.

## Credits

- Results and laps: [Jolpica F1](https://github.com/jolpica/jolpica-f1)
- Tyres, sectors, race control: [OpenF1](https://openf1.org)
- Track drawings: [julesr0y/f1-circuits-svg](https://github.com/julesr0y/f1-circuits-svg), CC BY 4.0
- Track lengths and altitudes: [bacinger/f1-circuits](https://github.com/bacinger/f1-circuits), MIT
- 3D engine: [three.js](https://threejs.org), MIT
- Terrain heights: [Open-Meteo](https://open-meteo.com) elevation API, Copernicus DEM GLO-90, CC BY 4.0
- Typeface: [Archivo](https://github.com/Omnibus-Type/Archivo), SIL Open Font License

Licence texts sit next to the bundled files in `wwwroot`. This is an unofficial fan project, not associated with Formula 1 or the FIA.
