#!/usr/bin/env python3
"""Measure file bytes to the first CPU tile from a fully opened native worker document.

Run with a fixed font environment and the same input file when comparing candidate
builds. Rendering covers the top-left 512 by 512 device pixels at scale 1.
Each sample owns a fresh worker. OS file and font caches may already be warm.
"""

import argparse
import hashlib
import json
from pathlib import Path
from time import perf_counter_ns

from native_worker import NativeWorker


def elapsed_ms(start, end):
    return round((end - start) / 1_000_000, 3)


def completed(worker, request_id):
    result = worker.wait(request_id, timeout=180)
    if not result["ok"]:
        raise RuntimeError(result)
    return result


def first_tile(worker, info):
    target = {key: info[key] for key in ("documentId", "revision")}
    start = perf_counter_ns()
    size = completed(worker, worker.submit({"op": "pageSize", "target": target, "page": 0}))["size"]
    measured = perf_counter_ns()
    response = completed(worker, worker.submit({
        "op": "renderTiledRegion", "target": target, "fontGeneration": info["fontGeneration"],
        "page": 0, "scale": 1,
        "region": {"x": 0, "y": 0, "width": min(512, size["width"]), "height": min(512, size["height"])},
    }))
    rendered = perf_counter_ns()
    # copy_buffer consumes and releases the native buffer, including on a copy error.
    pixels = worker.copy_buffer(response)
    copied = perf_counter_ns()
    for key in ("documentId", "revision", "fontGeneration"):
        if response[key] != info[key]:
            raise RuntimeError(f"Stale first-page tile ({key})")
    if (response["originX"] != 0 or response["originY"] != 0 or
            response["pixelFormat"] != "rgba8Premultiplied" or
            response["colorSpace"] != "srgb" or response["stride"] != response["width"] * 4 or
            len(pixels) != response["height"] * response["stride"]):
        raise RuntimeError("Unexpected first-page raster geometry or format")

    tile = {
        "pageSize": size, "pageCount": info["pageCount"],
        "width": response["width"], "height": response["height"],
        "rgbaSha256": hashlib.sha256(pixels).hexdigest(),
        "hasVisibleInk": any(a and min(r, g, b) + 32 < a for r, g, b, a in
                             zip(pixels[0::4], pixels[1::4], pixels[2::4], pixels[3::4])),
    }
    return tile, {
        "pageSizeMs": elapsed_ms(start, measured),
        "renderMs": elapsed_ms(measured, rendered),
        "bufferCopyReleaseMs": elapsed_ms(rendered, copied),
    }, copied


def measure(library, path):
    start = perf_counter_ns()
    data = path.read_bytes()
    read = perf_counter_ns()
    with NativeWorker(library) as worker:
        ready = perf_counter_ns()
        request_id = worker.open_bytes(data)
        submitted = perf_counter_ns()
        info = completed(worker, request_id)["info"]
        opened = perf_counter_ns()
        tile, timing, copied = first_tile(worker, info)
        target = {key: info[key] for key in ("documentId", "revision")}
        invalid = worker.wait(worker.open_bytes(b"invalid rhwp measurement fixture", replace=target))
        if invalid["ok"]:
            raise RuntimeError("Malformed replacement unexpectedly opened")
        retained, _, _ = first_tile(worker, info)
        if retained != tile:
            raise RuntimeError("A rejected replacement changed the previously published first page")
    return {
        "inputBytes": len(data), "inputSha256": hashlib.sha256(data).hexdigest(),
        "readMs": elapsed_ms(start, read), "workerCreateMs": elapsed_ms(read, ready),
        "submitMs": elapsed_ms(ready, submitted), "openCompletionWaitMs": elapsed_ms(submitted, opened),
        **timing, "readToTileBytesMs": elapsed_ms(start, copied), "tile": tile,
        "retainedAfterInvalidReplacement": True,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("documents", type=Path, nargs="+")
    parser.add_argument("--trials", type=int, default=3)
    args = parser.parse_args()
    if args.trials < 1:
        parser.error("--trials must be positive")
    results = []
    for path in args.documents:
        samples = [measure(args.library, path) for _ in range(args.trials)]
        if any((sample["inputSha256"], sample["tile"]) !=
               (samples[0]["inputSha256"], samples[0]["tile"]) for sample in samples):
            raise RuntimeError(f"Input or rendered first page changed between trials for {path}")
        results.append({"file": path.name, "samples": samples})
    print(json.dumps({
        "librarySha256": hashlib.sha256(args.library.read_bytes()).hexdigest(),
        "documents": results,
    }, indent=2))


if __name__ == "__main__":
    main()
