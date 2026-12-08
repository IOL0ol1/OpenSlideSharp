# OpenSlideSharp.Web

A sample web viewer for whole-slide images, built on `OpenSlideSharp.AspNetCore`. It merges openslide-python's `deepzoom_server.py` (one slide) and `deepzoom_multiserver.py` (a directory of slides) into one app, and it can also start with no slides at all: the pages then open them, by path or by upload, and switch between them.

```
dotnet run -c Release --project samples/OpenSlideSharp.Web                              # no slides; open them from the page
dotnet run -c Release --project samples/OpenSlideSharp.Web -- /data/slide.svs          # single slide
dotnet run -c Release --project samples/OpenSlideSharp.Web -- /data/slides/ -p 8080    # directory of slides, port 8080
```

Under `dotnet run` the working directory is the project directory, so give the path as an absolute one. Then open http://127.0.0.1:5000/ (or the port given with `-p`).

The app listens on `http://127.0.0.1:5000` only when nothing else sets an address: `-l`/`-p`, `--urls`, `ASPNETCORE_URLS`, `ASPNETCORE_HTTP_PORTS` (which the official container images set) and Kestrel endpoints in the configuration all take its place. Invalid arguments or options (for example `-s 0`) print the problem and the usage, and the app exits with code 2.

## Pages and endpoints

| URL | What |
|---|---|
| `/` | Single-slide mode: the viewer. Otherwise: the slides opened in the session, and in directory mode the tree of slides OpenSlide recognizes (listing cached for 60 seconds). |
| `/slide/{path}` | The viewer for one slide: associated images on the left, OpenSeadragon with a scale bar (from `openslide.mpp-x`/`mpp-y`) in the middle, properties on the right, and the other slides of the session to switch to. The OME-Zarr address and an "Open in vizarr" link are at the bottom. |
| `/dz/{slide}.dzi`, `/dz/{slide}_files/{level}/{col}_{row}.jpeg` | Deep Zoom (`MapDeepZoom`). |
| `/dz/{slide}/associated/{name}.dzi` | Deep Zoom of an associated image, such as `macro`. |
| `/zarr/{slide}.zarr/{key}`, `/zarr/{slide}/associated/{name}.zarr/{key}` | OME-Zarr (`MapOmeZarr`): open `/zarr/{slide}.zarr` as the store. Readable from other origins. |
| `/api/browse?path={path}` | What the open dialog lists: the subdirectories and the slides of a directory of the machine that runs the app. Without a path it starts at the user's home directory; given a file, it lists the file's directory. |
| `POST /api/open` | Opens a slide by its path on that machine, as `{ "path": "C:\\slides\\a.svs" }`. |
| `POST /api/upload` | Uploads one slide as the `file` part of a `multipart/form-data` body, of any size. |
| `DELETE /api/slides/{name}` | Removes a slide from the session, and its uploaded copy from disk. |

In single-slide mode the slide is named `slide`, so the Deep Zoom image is `/dz/slide.dzi` and the OME-Zarr store `/zarr/slide.zarr`. In directory mode the name is the path relative to the directory, for example `/dz/a/boxes.tiff.dzi`. Slides opened from the pages are named `slide-1`, `slide-2`, … (see [Opening slides](#opening-slides)). Status codes, content types and CORS are those of [OpenSlideSharp.AspNetCore](../../src/OpenSlideSharp.AspNetCore/README.md#endpoints).

"Open in vizarr" opens `https://hms-dbmi.github.io/vizarr/?source=<OME-Zarr address>`. The address is built from the request, so vizarr (which runs in your browser) can read it when the browser can reach the server, and `localhost` works.

## Opening slides

"Open slide…" on the page, or the dialog the index starts with when it has nothing to show, adds slides to the session:

- **File on this machine** asks for the path of a slide of the machine that runs the app, typed or picked in the browser panel, which lists the subdirectories and the files OpenSlide recognizes as slides. The server browses, so the files listed are the ones the app can read, not the ones of the machine the browser runs on.
- **Upload** takes slide files of the browser's machine, dropped on the dialog or chosen with the file picker. They are streamed to a temporary directory of the app, without a size limit, and opened from there. Over a network the whole file is copied, so a slide the app can already reach by path is quicker to open that way.

The slides of the session keep the order they were opened in, and the viewer's left pane and the index link to each other, so switching is a click. The session lives in memory: it is empty again after a restart.

Uploaded copies are deleted when their slide leaves the session and when the app stops. They are written under `OpenSlideSharp.Web` in the temporary directory of the platform, one directory per run; a copy left behind by a run that crashed is removed a day later.

## Options

The first positional argument is `SlidePath`: a file means single-slide mode, a directory directory mode, and none means the app starts empty. The other options mirror the Python scripts and set configuration values:

| Option | Configuration key |
|---|---|
| `-s`, `--size` | `OpenSlide:DeepZoom:TileSize` (default 254) |
| `-e`, `--overlap` | `OpenSlide:DeepZoom:Overlap` (default 1) |
| `-f`, `--format` | `OpenSlide:DeepZoom:Format`, `jpeg` or `png` |
| `-Q`, `--quality` | `OpenSlide:DeepZoom:Quality` (default 75) |
| `--color-mode` | `OpenSlide:ColorMode`, `default`, `embed` or `ignore` |
| `-l`, `--listen` | host of `urls` (default `127.0.0.1`) |
| `-p`, `--port` | port of `urls` (default `5000`) |
| `-B`, `--ignore-bounds` | sets `OpenSlide:DeepZoom:LimitBounds` and `OpenSlide:OmeZarr:LimitBounds` to `false` |

Two keys of the sample itself set the session: `Web:MaxOpenSlides` (default 20) is how many slides it keeps, the least recently opened one, and its uploaded copy, being dropped when it is full, and `Web:UploadDirectory` is where uploaded slides are copied, by default a directory per run under the temporary directory.

Any other configuration value can be set as `--Key=Value` (for example `--OpenSlide:OmeZarr:Compression=Gzip`), in `appsettings.json` or through environment variables (`OpenSlide__SlideCacheSize=20`).

## Color

`--color-mode` applies to each image (the slide and each associated image) with its own ICC profile:

- `default`: tiles and chunks are converted to sRGB. If a profile cannot be converted, Deep Zoom tiles carry it instead and OME-Zarr chunks stay unconverted, with a warning in the log.
- `embed`: pixels are left as they are and Deep Zoom tiles carry the profile. OME-Zarr cannot hold one, so its chunks are unconverted, with a warning.
- `ignore`: pixels are left as they are and the profile is dropped.

Images without a profile look the same in every mode.

## Logging

The log goes to the console. `appsettings.json` sets `Information` for the app and `Warning` for `Microsoft.AspNetCore`, so single requests are not logged. OpenSlideSharp.AspNetCore logs a warning once per image when a profile cannot be used as asked (see [Color](#color)), and an error when a slide enters the OpenSlide error state (the request gets a 500 and the slide is opened again on the next one). Files that OpenSlide cannot open are logged at `Debug`: `--Logging:LogLevel:OpenSlideSharp=Debug` shows them.

## Viewer assets

The viewer uses OpenSeadragon and its scale bar plugin, served from `/lib` without any CDN. The files are vendored in `assets/viewer/` at the repository root (see its README for sources, licenses and checksums) and copied to `wwwroot/lib` by the build.

The page scripts are in `wwwroot/viewer/` and use plain DOM APIs, with no jQuery: `viewer.js` for OpenSeadragon, `open-dialog.js` for the open dialog.

## Notes

- Do not expose this sample to untrusted networks as it is: it has no authentication, directory mode serves every slide below the directory, and the open endpoints browse and open any file of the machine that OpenSlide can read and accept uploads of any size. They are meant for the local viewer the sample starts as.
- Uploaded slides are untrusted input. On Windows a corrupt one can terminate the process when it is decoded, as described in [the known issue](../../docs/known-issues/windows-cfg-longjmp-crash.md).
- OpenSlide itself comes from `artifacts/native` through `eng/OpenSlideNative.targets`; run `eng/Get-OpenSlide.ps1` first in a fresh checkout.
