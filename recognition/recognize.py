import argparse
import hashlib
import json
import sys
from itertools import product
from pathlib import Path

import cv2
import numpy as np


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_png(path):
    data = path.read_bytes()
    if not data.startswith(b"\x89PNG\r\n\x1a\n"):
        raise ValueError(f"Expected PNG: {path}")
    frame = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_COLOR)
    if frame is None:
        raise ValueError(f"Could not decode PNG: {path}")
    return frame, hashlib.sha256(frame.tobytes()).digest()


def crop(frame, x, y, width, height):
    if x < 0 or y < 0 or x + width > frame.shape[1] or y + height > frame.shape[0]:
        return None
    return frame[y:y + height, x:x + width]


def anchor(frame, template, expected, tolerance):
    height, width = template.shape
    x, y = expected
    dx, dy = tolerance
    left, top = max(0, x - dx), max(0, y - dy)
    area = frame[top:y + height + dy, left:x + width + dx]
    if area.shape[0] < height or area.shape[1] < width:
        return None, 0.0
    scores = cv2.matchTemplate(area, template, cv2.TM_CCOEFF_NORMED)
    _, score, _, (offset_x, offset_y) = cv2.minMaxLoc(scores)
    return (left + offset_x, top + offset_y), score


def slot_patch(frame, center, radius):
    return crop(frame, center[0] - radius, center[1] - radius, radius * 2, radius * 2)


axis = np.arange(48) - 23.5
diamond = np.abs(axis[:, None]) + np.abs(axis) < 20
slot_shifts = tuple(product((-1, 0, 1), repeat=2))


def glyph(patch):
    # The minimum RGB channel suppresses the coloured background and preserves white ink.
    neutral = cv2.resize(patch.min(axis=2), (48, 48), interpolation=cv2.INTER_AREA)
    ink = np.clip((neutral.astype(np.float32) - 120) / 100, 0, 1)
    # Smooth small sampling differences between the 64px game slot and larger art.
    return cv2.GaussianBlur(ink * diamond, (3, 3), 0.5)


def catalog_patch(path, expected_hash):
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != expected_hash:
        raise ValueError(f"Catalog artwork differs from the profile checksum: {path}")
    image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_UNCHANGED)
    if image is None or image.shape != (256, 256, 4):
        raise ValueError(f"Expected a 256 x 256 catalog icon with alpha: {path}")
    return (image[:, :, :3].astype(np.uint16) * image[:, :, 3:4] // 255).astype(np.uint8)


def empty_signature(patch):
    gray = cv2.cvtColor(patch, cv2.COLOR_BGR2GRAY)
    shape = cv2.resize(gray, (48, 48), interpolation=cv2.INTER_AREA)
    return shape.astype(np.float32)


def similarity(first, second):
    norm = np.linalg.norm(first) * np.linalg.norm(second)
    return float(np.vdot(first, second) / norm) if norm > 0 else 0.0


class Recognizer:
    def __init__(self, profile, assets, catalog=None):
        self.profile = profile
        self.source_matches = set()
        self.source_hashes = set()
        sources = {}

        def source(entry):
            self.source_matches.add(entry["match"])
            file = assets / entry["file"]
            if file not in sources:
                sources[file], digest = read_png(file)
                self.source_hashes.add(digest)
            return sources[file]

        layout = cv2.cvtColor(source(profile["layoutSource"]), cv2.COLOR_BGR2GRAY)
        layout_size = list(layout.shape[::-1])
        if layout_size == profile["referenceSize"]:
            lx, ly = 0, 0
        elif layout_size == [2560, 1440]:
            lx, ly = 20, 0
        else:
            raise ValueError("Layout source must be 2560 x 1440 or match referenceSize (2517 x 1426)")
        self.header = [
            ((box[0], box[1]), crop(layout, box[0] + lx, box[1] + ly, box[2], box[3]))
            for box in profile["header"]
        ]
        mx, my, mw, mh = profile["survivorMarker"]
        self.marker = crop(layout, mx + lx, my + ly, mw, mh)
        if self.marker is None or any(template is None for _, template in self.header):
            raise ValueError("Layout template lies outside its PNG")
        perks = []
        self.empty = []
        for entry in profile["templates"]:
            if catalog and not (assets / entry["file"]).is_file():
                continue
            patch = slot_patch(source(entry), entry["center"], entry["radius"])
            if patch is None:
                raise ValueError(f"Template lies outside its PNG: {entry}")
            if entry["state"] == "empty":
                shape = empty_signature(patch)
                if shape.std() < 3 or glyph(patch).sum() >= 24:
                    raise ValueError(f"Empty template must show a distinct low-ink slot: {entry}")
                self.empty.append(shape)
            elif entry["state"] == "perk":
                perks.append((entry, glyph(patch)))
            else:
                raise ValueError(f"Invalid template state: {entry}")
        if catalog:
            for entry in catalog["perks"]:
                patch = catalog_patch(assets / "catalog" / entry["image"], entry["sha256"])
                perks.append((entry, glyph(patch)))
        self.perks = [entry for entry, _ in perks]
        self.perk_vectors = np.empty((len(perks), diamond.size), np.float32)
        for index, (entry, pattern) in enumerate(perks):
            norm = np.linalg.norm(pattern)
            if norm == 0:
                raise ValueError(f"Perk template has no visible glyph: {entry['id']}")
            self.perk_vectors[index] = pattern.ravel() / norm

        # Optional lobby/summary templates for automatic match-reset detection in live mode.
        self.gear_template = None
        self.auric_template = None
        lobby_path = assets / "lobby.png"
        if lobby_path.is_file():
            try:
                lobby_img, _ = read_png(lobby_path)
                lh, lw = lobby_img.shape[:2]
                if lh >= 1370 and lw >= 2150:
                    dx = 20 if (lw == 2560 and lh == 1440) else 0
                    dy_bot = lh - 1381 if (lw == 2560 and lh == 1440) else 0
                    self.gear_template = cv2.cvtColor(
                        lobby_img[1310 + dy_bot:1368 + dy_bot, 464 + dx:522 + dx], cv2.COLOR_BGR2GRAY
                    )
                    self.auric_template = lobby_img[65:101, 1874 + dx:1910 + dx].copy()
            except ValueError:
                pass

    def detect_reset_screen(self, frame, gray):
        h, w = gray.shape
        dark = float((gray < 18).mean())
        top_dark = float((gray[:int(h * 0.65), :] < 18).mean())
        if top_dark >= 0.92 and dark >= 0.88:
            return "loading"
        if self.gear_template is not None:
            roi = gray[int(h * 0.88):h, int(w * 0.05):int(w * 0.45)]
            if roi.shape[0] >= self.gear_template.shape[0] and roi.shape[1] >= self.gear_template.shape[1]:
                score = float(cv2.minMaxLoc(cv2.matchTemplate(roi, self.gear_template, cv2.TM_CCOEFF_NORMED))[1])
                if score >= 0.75:
                    return "lobby_or_summary"
        if self.auric_template is not None:
            roi = frame[0:int(h * 0.14), int(w * 0.60):w]
            if roi.shape[0] >= self.auric_template.shape[0] and roi.shape[1] >= self.auric_template.shape[1]:
                score = float(cv2.minMaxLoc(cv2.matchTemplate(roi, self.auric_template, cv2.TM_CCOEFF_NORMED))[1])
                if score >= 0.70:
                    return "lobby_or_summary"
        return "gameplay"

    def classify(self, patch):
        if patch is None:
            return {"state": "unknown"}
        ink = glyph(patch)
        if ink.sum() < 24:
            shape = empty_signature(patch)
            for template in self.empty:
                if abs(shape.mean() - template.mean()) <= 20:
                    score = similarity(shape - shape.mean(), template - template.mean())
                    if score >= 0.94:
                        return {"state": "empty", "score": round(score, 3)}
            return {"state": "unknown"}

        # Keep one score per identity so repeated exemplars do not compete with each other.
        # The diamond mask leaves blank edges for these one-pixel translations.
        variants = np.stack([np.roll(ink, shift, axis=(0, 1)).ravel() for shift in slot_shifts])
        similarities = (self.perk_vectors @ variants.T).max(axis=1) / np.linalg.norm(ink)
        scores = {}
        for index, (entry, value) in enumerate(zip(self.perks, similarities)):
            key = entry.get("name") or entry["id"]
            score = float(value)
            if key not in scores or scores[key][0] < score:
                scores[key] = (score, entry, index)
        ranked = sorted(scores.values(), key=lambda item: item[0], reverse=True)
        if not ranked:
            return {"state": "unknown"}
        score, best, best_index = ranked[0]
        second_score = ranked[1][0] if len(ranked) > 1 else 0.0
        margin = score - second_score
        pair_sim = float(self.perk_vectors[best_index] @ self.perk_vectors[ranked[1][2]]) if len(ranked) > 1 else 0.0
        relative_margin = margin / max(1e-6, 1.0 - pair_sim)
        result = {"state": "unknown", "score": round(score, 3), "margin": round(margin, 3)}
        # Accept clear matches, high-relative-margin matches between similar icons, or strong-lead matches.
        if (
            (score >= 0.87 and margin >= 0.10)
            or (score >= 0.97 and margin >= 0.06)
            or (score >= 0.87 and margin >= 0.04 and relative_margin >= 0.45)
            or (score >= 0.80 and margin >= 0.15)
        ):
            result["template"] = best["id"]
            if best.get("name"):
                result.update(state="perk", name=best["name"])
            elif best.get("candidateNames"):
                result["candidateNames"] = best["candidateNames"]
        return result

    def recognize(self, frame):
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        actual_height, actual_width = gray.shape
        width, height = self.profile["referenceSize"]
        result = {"size": [actual_width, actual_height], "matchDetails": False, "rows": []}
        if abs(actual_width - width) > 140 or abs(actual_height - height) > 140:
            result["reason"] = "unsupported_geometry"
            return result

        hits = [anchor(gray, template, point, (100, 70)) for point, template in self.header]
        result["headerScores"] = [round(score, 3) for _, score in hits]
        if any(score < 0.76 for _, score in hits):
            result["screenType"] = self.detect_reset_screen(frame, gray)
            return result
        shifts = [(hit[0] - point[0], hit[1] - point[1])
                  for (hit, _), (point, _) in zip(hits, self.header)]
        if any(max(axis_shifts) - min(axis_shifts) > 3 for axis_shifts in zip(*shifts)):
            result["screenType"] = self.detect_reset_screen(frame, gray)
            return result
        result["matchDetails"] = all(score >= 0.86 for _, score in hits)
        if result["matchDetails"]:
            result["screenType"] = "match_details"

        rows = []
        for index, (x, y) in enumerate(self.profile["rowOrigins"], 1):
            expected = (x + (actual_width - width) // 2, y + (actual_height - height) // 2)
            point, score = anchor(gray, self.marker, expected, (82, 62))
            if score >= 0.80:
                rows.append((index, point, score, (point[0] - x, point[1] - y)))
        if not rows:
            return result

        # A single translation must describe the visible rows of the fixed-pitch grid.
        def agrees(first, second):
            return all(abs(a - b) <= 3 for a, b in zip(first[3], second[3]))

        origin = max(rows, key=lambda row: (sum(agrees(row, other) for other in rows), row[2]))
        if len(rows) > 1 and sum(agrees(origin, other) for other in rows) < 2:
            return result
        if len(rows) == 1 and (not result["matchDetails"] or origin[2] < 0.88):
            return result
        result["matchDetails"] = True
        result["screenType"] = "match_details"
        matched = {row[0]: row for row in rows if agrees(origin, row)}
        grid_shift = origin[3]
        for index, (x, y) in enumerate(self.profile["rowOrigins"], 1):
            if index in matched:
                _, point, score, _ = matched[index]
                inferred = False
            else:
                point = (x + grid_shift[0], y + grid_shift[1])
                score = 0.0
                inferred = True
            rx, ry = point
            if not (0 <= rx < actual_width and 0 <= ry < actual_height):
                continue
            slots = []
            for dx, dy in self.profile["slotOffsets"]:
                center = (rx + dx, ry + dy)
                patch = slot_patch(frame, center, self.profile["slotRadius"])
                slots.append({"center": center, **self.classify(patch)})
            row_entry = {"row": index, "markerScore": round(score, 3), "slots": slots}
            if inferred:
                row_entry["inferred"] = True
            result["rows"].append(row_entry)
        return result


def evaluate(labels, results, recognizer):
    report = {}
    seen = set()
    match_splits = {}
    seen_images = {}
    for label in labels:
        match = label["match"]
        split = label["split"]
        file = label["file"]
        if split not in {"calibration", "holdout"}:
            raise ValueError(f"Invalid split: {split}")
        if file in seen:
            raise ValueError(f"Duplicate annotation: {file}")
        seen.add(file)
        result, digest = results[file]
        if (match_splits.setdefault(match, split) != split
                or (split == "holdout" and (match in recognizer.source_matches
                                            or digest in recognizer.source_hashes))):
            raise ValueError(f"Data leakage across splits: {file}")
        if digest in seen_images:
            raise ValueError(f"Duplicate annotated PNG pixels: {seen_images[digest]} and {file}")
        seen_images[digest] = file
        counts = report.setdefault(split, dict(positiveFrames=0, negativeFrames=0, unsupportedNegatives=0,
            falsePositives=0, falseNegatives=0, visibleSlots=0, labeledVisibleSlots=0,
            knownPerks=0, namedKnownPerks=0, namedOnLabeledSlots=0, correctNames=0,
            namedOnUnlabeledSlots=0, emptySlots=0, correctEmpty=0, expectedRows=0,
            missedRows=0, extraRows=0, aliasOnlyLabels=0, correctAliasFamilies=0))
        expected = label["matchDetails"]
        detected = result["matchDetails"]
        counts["positiveFrames" if expected else "negativeFrames"] += 1
        counts["falsePositives"] += int(detected and not expected)
        counts["falseNegatives"] += int(expected and not detected)
        if not expected:
            counts["unsupportedNegatives"] += int(result.get("reason") == "unsupported_geometry")
            continue
        actual_rows = {row["row"]: row["slots"] for row in result["rows"]}
        expected_rows = set(map(int, label["rows"]))
        counts["expectedRows"] += len(expected_rows)
        counts["missedRows"] += len(expected_rows - actual_rows.keys())
        counts["extraRows"] += len(actual_rows.keys() - expected_rows)
        for row_number, slots in label["rows"].items():
            if len(slots) != 4:
                raise ValueError(f"An annotated row must have four slots: {file}")
            actual = actual_rows.get(int(row_number), [{}] * 4)
            for truth, slot in zip(slots, actual):
                name = slot.get("name")
                counts["visibleSlots"] += 1
                if truth is None:
                    counts["namedOnUnlabeledSlots"] += int(name is not None)
                    continue
                counts["labeledVisibleSlots"] += 1
                if isinstance(truth, list):
                    counts["knownPerks"] += 1
                    counts["aliasOnlyLabels"] += 1
                    counts["correctAliasFamilies"] += int(set(slot.get("candidateNames", [])) == set(truth))
                    counts["namedOnUnlabeledSlots"] += int(name is not None)
                    continue
                counts["namedOnLabeledSlots"] += int(name is not None)
                if truth == "":
                    counts["emptySlots"] += 1
                    counts["correctEmpty"] += int(slot.get("state") == "empty")
                else:
                    counts["knownPerks"] += 1
                    counts["namedKnownPerks"] += int(name is not None)
                    counts["correctNames"] += int(name == truth)
        counts["namedOnUnlabeledSlots"] += sum(
            "name" in slot for number, slots in actual_rows.items()
            if str(number) not in label["rows"] for slot in slots)

    for counts in report.values():
        named = counts["namedOnLabeledSlots"]
        known = counts["knownPerks"]
        counts["namedAccuracy"] = counts["correctNames"] / named if named else None
        counts["knownPerkCoverage"] = counts["namedKnownPerks"] / known if known else None
        counts["correctKnownPerkCoverage"] = counts["correctNames"] / known if known else None
    return report


def read_image_any(path):
    frame = cv2.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv2.IMREAD_COLOR)
    if frame is None:
        raise ValueError(f"Could not decode image: {path}")
    return frame


def serve(recognizer, profile_id):
    print(json.dumps({"ready": True, "profile": profile_id}, ensure_ascii=True), flush=True)
    for line in sys.stdin:
        raw = line.strip()
        if not raw:
            continue
        if raw == "QUIT":
            break
        try:
            path = Path(raw)
            frame = read_image_any(path)
            res = {"file": path.name, **recognizer.recognize(frame)}
            print(json.dumps({"ok": True, "frame": res}, ensure_ascii=True), flush=True)
        except Exception as exc:
            print(json.dumps({"ok": False, "error": str(exc)}, ensure_ascii=True), flush=True)


def main():
    parser = argparse.ArgumentParser(description="Recognize Match Details from local PNG files.")
    parser.add_argument("input", type=Path, nargs="?", help="PNG file or directory of PNG files")
    parser.add_argument("--assets", type=Path, required=True, help="Directory with the profile source PNGs")
    parser.add_argument("--profile", type=Path, default=Path(__file__).with_name("starter-profile.json"))
    parser.add_argument("--labels", type=Path, help="Optional JSON annotations for the input PNGs")
    parser.add_argument("--serve", action="store_true", help="Keep recognizer loaded and process image paths from stdin")
    args = parser.parse_args()
    profile = read_json(args.profile)
    catalog = read_json(args.profile.parent / profile["catalog"]) if "catalog" in profile else None
    recognizer = Recognizer(profile, args.assets, catalog)
    if args.serve:
        serve(recognizer, profile["id"])
        return
    if args.input is None:
        raise ValueError("Provide an input PNG path/directory or use --serve")
    paths = (sorted(path for path in args.input.iterdir() if path.is_file() and path.suffix.lower() == ".png")
             if args.input.is_dir() else [args.input])
    if not paths:
        raise ValueError(f"No PNG files in {args.input}")
    results = {}
    for path in paths:
        frame, digest = read_png(path)
        results[path.name] = ({"file": path.name, **recognizer.recognize(frame)}, digest)
    output = {"profile": profile["id"], "frames": [result for result, _ in results.values()]}
    if args.labels:
        output["metrics"] = evaluate(read_json(args.labels), results, recognizer)
    print(json.dumps(output, ensure_ascii=True, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, cv2.error) as exc:
        sys.exit(str(exc))
