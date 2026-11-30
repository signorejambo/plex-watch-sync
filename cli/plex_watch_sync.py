#!/usr/bin/env python3
"""Sync Plex watch history to Trakt and Letterboxd.

The script reads Plex's session history. It never sends episode data to
Letterboxd (which is film-only). Trakt receives films and TV episodes.
Set credentials in environment variables; use --apply to make changes.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from urllib.parse import quote

import requests
import xml.etree.ElementTree as ET

PLEX_HEADERS = {"Accept": "application/json, application/xml"}
TRAKT_API = "https://api.trakt.tv"
LETTERBOXD_API = "https://api.letterboxd.com/api/v0"
CLIENT_ID = "plex-watch-sync"


def required(name: str) -> str:
    value = os.getenv(name, "").strip()
    if not value:
        raise RuntimeError(f"Missing required environment variable: {name}")
    return value


def parse_guid_list(item: dict[str, Any]) -> dict[str, str]:
    """Return available external IDs from Plex's guid and Guid fields."""
    values: list[str] = []
    if item.get("guid"):
        values.append(str(item["guid"]))
    for entry in item.get("Guid", []) or []:
        if isinstance(entry, dict) and entry.get("id"):
            values.append(str(entry["id"]))
    found: dict[str, str] = {}
    for value in values:
        match = re.search(r"(?:^|[./:])(tmdb|imdb|tvdb)://?([^/?#]+)", value, re.I)
        if match:
            kind, identifier = match.group(1).lower(), match.group(2)
            if kind == "imdb" and not identifier.startswith("tt"):
                identifier = "tt" + identifier
            found.setdefault(kind, identifier)
    return found


def get_history(base_url: str, token: str, account_id: str | None) -> list[dict[str, Any]]:
    headers = {**PLEX_HEADERS, "X-Plex-Token": token, "X-Plex-Client-Identifier": CLIENT_ID}
    history: list[dict[str, Any]] = []
    offset, page_size, total = 0, 100, None
    while total is None or offset < total:
        params: dict[str, Any] = {"sort": "viewedAt:asc", "X-Plex-Container-Start": offset,
                                  "X-Plex-Container-Size": page_size}
        if account_id:
            params["accountID"] = account_id
        response = requests.get(f"{base_url.rstrip('/')}/status/sessions/history/all",
                                headers=headers, params=params, timeout=45)
        response.raise_for_status()
        content_type = response.headers.get("Content-Type", "")
        if "json" in content_type:
            container = response.json().get("MediaContainer", {})
            records = container.get("Metadata", []) or []
            total = int(container.get("totalSize", len(records)))
        else:
            root = ET.fromstring(response.content)
            container = root if root.tag == "MediaContainer" else root.find("MediaContainer")
            if container is None:
                raise RuntimeError("Plex returned an unexpected history response")
            records = [dict(node.attrib) for node in container.findall("Video")]
            total = int(container.attrib.get("totalSize", len(records)))
        if not records:
            break
        history.extend(records)
        offset += len(records)
    return history


def trakt_headers() -> dict[str, str]:
    return {"Content-Type": "application/json", "trakt-api-version": "2",
            "trakt-api-key": required("TRAKT_CLIENT_ID"),
            "Authorization": f"Bearer {required('TRAKT_ACCESS_TOKEN')}"}


def trakt_item(record: dict[str, Any]) -> tuple[str, dict[str, Any]] | None:
    ids = parse_guid_list(record)
    watched_at = datetime.fromtimestamp(int(record["viewedAt"]), timezone.utc).isoformat().replace("+00:00", "Z")
    kind = record.get("type")
    if kind == "movie":
        external = {key: ids[key] for key in ("tmdb", "imdb") if key in ids}
        if not external:
            return None
        return "movies", {"watched_at": watched_at, "ids": external}
    if kind == "episode":
        show_ids = parse_guid_list({"guid": record.get("grandparentGuid"),
                                    "Guid": record.get("Guid", [])})
        # Some Plex servers put the series ID only on the episode's nested Guid list.
        show_ids = {key: value for key, value in show_ids.items() if key in ("tmdb", "imdb", "tvdb")}
        season, number = record.get("parentIndex"), record.get("index")
        if not show_ids or season is None or number is None:
            return None
        return "episodes", {"watched_at": watched_at, "ids": show_ids,
                             "season": int(season), "number": int(number)}
    return None


def post_trakt(entries: dict[str, list[dict[str, Any]]], dry_run: bool) -> int:
    if not entries or dry_run:
        return sum(len(items) for items in entries.values())
    response = requests.post(f"{TRAKT_API}/sync/history", headers=trakt_headers(),
                             json=entries, timeout=45)
    response.raise_for_status()
    body = response.json()
    not_found = body.get("not_found", {})
    if not_found:
        print(f"Trakt could not match some items: {json.dumps(not_found)}", file=sys.stderr)
    return sum(len(items) for items in entries.values())


def letterboxd_mark_watched(record: dict[str, Any], dry_run: bool) -> bool:
    ids = parse_guid_list(record)
    identifier = ids.get("tmdb") or ids.get("imdb")
    if not identifier:
        return False
    if dry_run:
        return True
    token = required("LETTERBOXD_ACCESS_TOKEN")
    lb_id = f"tmdb:{ids['tmdb']}" if ids.get("tmdb") else f"imdb:{ids['imdb']}"
    response = requests.patch(
        f"{LETTERBOXD_API}/film/{quote(lb_id, safe=':')}/me",
        headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json"},
        json={"watched": True}, timeout=45,
    )
    if response.status_code == 404:
        print(f"Letterboxd film not found: {record.get('title')} ({identifier})", file=sys.stderr)
        return False
    response.raise_for_status()
    return True


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apply", action="store_true", help="write updates to Trakt and Letterboxd")
    parser.add_argument("--account-id", help="Plex account ID to filter history (recommended for shared servers)")
    parser.add_argument("--state", type=Path, default=Path("plex-watch-sync-state.json"),
                        help="local file recording Plex history items already synced")
    parser.add_argument("--since", type=int, default=0, help="only include history after this Unix timestamp")
    args = parser.parse_args()
    dry_run = not args.apply

    base_url, token = required("PLEX_URL"), required("PLEX_TOKEN")
    if not dry_run:
        required("TRAKT_CLIENT_ID"); required("TRAKT_ACCESS_TOKEN")
        required("LETTERBOXD_ACCESS_TOKEN")
    state = json.loads(args.state.read_text("utf-8")) if args.state.exists() else {}
    trakt_synced = set(state.get("trakt_synced", []))
    letterboxd_synced = set(state.get("letterboxd_synced", []))
    records = get_history(base_url, token, args.account_id or os.getenv("PLEX_ACCOUNT_ID"))
    trakt_payload: dict[str, list[dict[str, Any]]] = {"movies": [], "episodes": []}
    trakt_keys: list[str] = []
    candidates: list[tuple[str, dict[str, Any]]] = []
    for record in records:
        key = str(record.get("historyKey", "")) or str(record.get("ratingKey", "")) + ":" + str(record.get("viewedAt", ""))
        if not key or int(record.get("viewedAt", 0)) < args.since:
            continue
        item = trakt_item(record)
        if item and key not in trakt_synced:
            category, payload = item
            trakt_payload[category].append(payload)
            trakt_keys.append(key)
        if record.get("type") == "movie" and key not in letterboxd_synced:
            candidates.append((key, record))

    film_count = 0
    if dry_run:
        print("Dry run: no service changes will be made. Add --apply to sync.")
    # Submit Trakt as one batch; it reports unmatched IDs in its response.
    try:
        trakt_count = post_trakt({k: v for k, v in trakt_payload.items() if v}, dry_run)
    except Exception:
        raise
    if not dry_run and trakt_keys:
        trakt_synced.update(trakt_keys)
        state["trakt_synced"] = sorted(trakt_synced)
        args.state.write_text(json.dumps(state, indent=2), encoding="utf-8")
    for key, record in candidates:
        if record.get("type") == "movie":
            if letterboxd_mark_watched(record, dry_run):
                film_count += 1
                if not dry_run:
                    letterboxd_synced.add(key)
                    state["letterboxd_synced"] = sorted(letterboxd_synced)
                    args.state.write_text(json.dumps(state, indent=2), encoding="utf-8")
    print(f"Plex history records: {len(records)}; queued for Trakt: {trakt_count}; films for Letterboxd: {film_count}.")
    if dry_run:
        print("No state was saved. Review the counts, then run again with --apply.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except requests.HTTPError as exc:
        print(f"Service request failed: {exc}", file=sys.stderr)
        raise SystemExit(1)
    except (RuntimeError, KeyError, ValueError) as exc:
        print(f"Configuration or data error: {exc}", file=sys.stderr)
        raise SystemExit(2)
