"""Preview/apply a narrow CORS rule for browser media uploads; existing rules are preserved."""
from __future__ import annotations

import argparse
import importlib.util
import json
from pathlib import Path
from urllib.parse import urlsplit


def build_rules(existing: list[dict], origins: list[str]) -> list[dict]:
    origins = sorted(set(origins))
    if not origins:
        raise ValueError("At least one explicit frontend origin is required.")
    for origin in origins:
        parsed = urlsplit(origin)
        if (parsed.scheme not in {"http", "https"} or not parsed.hostname
                or parsed.username or parsed.password or parsed.path
                or parsed.query or parsed.fragment or "*" in origin):
            raise ValueError("Origins must be exact scheme://host[:port] values without paths or wildcards.")
        _ = parsed.port
    rule = {
        "AllowedOrigins": origins,
        "AllowedMethods": ["GET", "HEAD", "PUT"],
        "AllowedHeaders": ["Content-Type", "Range"],
        "ExposeHeaders": ["ETag"],
        "MaxAgeSeconds": 3600,
    }
    for previous in existing:
        headers = {h.lower() for h in previous.get("AllowedHeaders", [])}
        if (set(origins) <= set(previous.get("AllowedOrigins", []))
                and set(rule["AllowedMethods"]) <= set(previous.get("AllowedMethods", []))
                and ("*" in headers or {"content-type", "range"} <= headers)):
            return existing
    return [*existing, rule]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--env-file", type=Path, default=Path(__file__).resolve().parents[1] / ".env")
    parser.add_argument("--bucket", default="exam-media")
    parser.add_argument("--origin", action="append", default=[])
    parser.add_argument("--backup-file", type=Path)
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--apply", action="store_true")
    action.add_argument("--restore-from", type=Path)
    args = parser.parse_args()
    spec = importlib.util.spec_from_file_location("storage", Path(__file__).with_name("upload-lr-listening-media.py"))
    storage = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(storage)
    client = storage.create_s3_client(storage.load_env_config(args.env_file))
    if args.restore_from:
        backup = json.loads(args.restore_from.read_text(encoding="utf-8"))
        if backup["bucket"] != args.bucket:
            raise ValueError("Backup bucket does not match --bucket.")
        if backup["rules"]:
            client.put_bucket_cors(Bucket=args.bucket, CORSConfiguration={"CORSRules": backup["rules"]})
        else:
            client.delete_bucket_cors(Bucket=args.bucket)
        print(json.dumps({"bucket": args.bucket, "restored": True}))
        return
    try:
        existing = client.get_bucket_cors(Bucket=args.bucket)["CORSRules"]
    except Exception as error:
        if getattr(error, "response", {}).get("Error", {}).get("Code") != "NoSuchCORSConfiguration":
            raise
        existing = []
    rules = build_rules(existing, args.origin)
    changed = rules != existing
    if args.apply and changed:
        if not args.backup_file:
            raise ValueError("--backup-file is required before applying a change.")
        args.backup_file.parent.mkdir(parents=True, exist_ok=True)
        with args.backup_file.open("x", encoding="utf-8") as file:
            json.dump({"bucket": args.bucket, "rules": existing}, file, indent=2)
        client.put_bucket_cors(Bucket=args.bucket, CORSConfiguration={"CORSRules": rules})
        actual = client.get_bucket_cors(Bucket=args.bucket)["CORSRules"]
        if build_rules(actual, args.origin) != actual:
            raise RuntimeError("Storage did not retain the required CORS rule; inspect the saved backup.")
    print(json.dumps({"bucket": args.bucket, "applied": args.apply, "changed": changed, "rules": rules}, indent=2))


if __name__ == "__main__":
    main()
