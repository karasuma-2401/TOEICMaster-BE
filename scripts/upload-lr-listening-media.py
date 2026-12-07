#!/usr/bin/env python3
"""
Upload Collins TOEIC Listening MP3 audio and Part 1 PNG images to Cloudflare R2 / S3-compatible object storage.

Reads credentials from .env (or --env-file / TOEICMASTER_SEED_ENV_FILE) without printing secrets,
uploads every item from <bundle-dir>/media-manifest.json under exam-media/seed/toeic-lr/listening/collins-01/...,
and verifies sample audio & image objects via HEAD + presigned GET HTTP 200.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.request
from pathlib import Path

import boto3
from botocore.config import Config
from botocore.exceptions import ClientError
from dotenv import dotenv_values


def load_env_config(env_path: Path) -> dict[str, str]:
    if not env_path.exists():
        raise FileNotFoundError(f"Env file not found: {env_path}")
    raw = dotenv_values(env_path)
    cfg = {k: v for k, v in raw.items() if k and v is not None}
    for key in (
        "MINIO_ENDPOINT",
        "Minio__Endpoint",
        "MINIO_ACCESS_KEY",
        "Minio__AccessKey",
        "MINIO_ROOT_USER",
        "MINIO_SECRET_KEY",
        "Minio__SecretKey",
        "MINIO_ROOT_PASSWORD",
        "MINIO_BUCKET",
        "Minio__Bucket",
        "MINIO_USE_SSL",
        "Minio__UseSsl",
        "MINIO_PUBLIC_BASE_URL",
    ):
        if os.environ.get(key):
            cfg[key] = os.environ[key]
    return cfg


def get_cfg(cfg: dict[str, str], *names: str, default: str | None = None) -> str:
    for name in names:
        if name in cfg and cfg[name].strip():
            return cfg[name].strip()
    if default is not None:
        return default
    raise KeyError(f"Missing required storage configuration key (tried {', '.join(names)})")


def create_s3_client(cfg: dict[str, str]):
    endpoint = get_cfg(cfg, "MINIO_ENDPOINT", "Minio__Endpoint")
    use_ssl = get_cfg(cfg, "MINIO_USE_SSL", "Minio__UseSsl", default="true").lower() == "true"
    access_key = get_cfg(cfg, "MINIO_ACCESS_KEY", "Minio__AccessKey", "MINIO_ROOT_USER")
    secret_key = get_cfg(cfg, "MINIO_SECRET_KEY", "Minio__SecretKey", "MINIO_ROOT_PASSWORD")

    if endpoint.startswith("http://") or endpoint.startswith("https://"):
        endpoint_url = endpoint
    else:
        scheme = "https" if use_ssl else "http"
        endpoint_url = f"{scheme}://{endpoint}"

    return boto3.client(
        "s3",
        endpoint_url=endpoint_url,
        aws_access_key_id=access_key,
        aws_secret_access_key=secret_key,
        region_name="auto",
        config=Config(signature_version="s3v4", s3={"addressing_style": "path"}),
    )


def object_exists_with_size(client, bucket: str, key: str, expected_size: int) -> bool:
    try:
        head = client.head_object(Bucket=bucket, Key=key)
        return int(head.get("ContentLength", -1)) == expected_size
    except ClientError as exc:
        code = str(exc.response.get("Error", {}).get("Code", ""))
        if code in ("404", "NoSuchKey", "NotFound"):
            return False
        raise


def verify_presigned_get(client, bucket: str, key: str, expected_type: str) -> None:
    url = client.generate_presigned_url(
        "get_object",
        Params={"Bucket": bucket, "Key": key},
        ExpiresIn=300,
    )
    req = urllib.request.Request(url, method="GET")
    with urllib.request.urlopen(req, timeout=20) as resp:
        if resp.status != 200:
            raise RuntimeError(f"Presigned GET for {key} returned HTTP {resp.status}")
        ctype = resp.headers.get("Content-Type", "")
        if expected_type.split("/")[0] not in ctype and ctype != expected_type:
            print(f"  Warning: unexpected Content-Type {ctype!r} for {key}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Upload TOEIC Listening media bundle to Cloudflare R2 / MinIO.")
    parser.add_argument("--bundle-dir", required=True, help="Directory containing media-manifest.json and media files.")
    parser.add_argument(
        "--env-file",
        default=os.environ.get("TOEICMASTER_SEED_ENV_FILE", ""),
        help="Path to .env file (defaults to TOEICMASTER_SEED_ENV_FILE or BE/.env).",
    )
    parser.add_argument("--force", action="store_true", help="Re-upload even if remote object size matches.")
    args = parser.parse_args()

    repo_root = Path(__file__).resolve().parents[1]
    env_path = Path(args.env_file) if args.env_file else (repo_root / ".env")
    bundle_dir = Path(args.bundle_dir)
    manifest_path = bundle_dir / "media-manifest.json"
    if not manifest_path.exists():
        raise FileNotFoundError(f"Missing media-manifest.json at {manifest_path}")

    cfg = load_env_config(env_path)
    bucket = get_cfg(cfg, "MINIO_BUCKET", "Minio__Bucket", default="exam-media")
    client = create_s3_client(cfg)
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    items = manifest["items"]

    uploaded = 0
    skipped = 0
    sample_audio = None
    sample_image = None

    print(f"Uploading {len(items)} media assets to bucket '{bucket}'...")
    for idx, item in enumerate(items, start=1):
        key = item["objectKey"]
        rel = item["relativePath"]
        content_type = item["contentType"]
        local_file = bundle_dir / rel
        if not local_file.exists():
            raise FileNotFoundError(f"Missing local file: {local_file}")
        size = local_file.stat().st_size
        if size != int(item["byteSize"]):
            raise RuntimeError(f"Size mismatch for {rel}: disk={size}, manifest={item['byteSize']}")

        if not args.force and object_exists_with_size(client, bucket, key, size):
            skipped += 1
        else:
            client.upload_file(
                str(local_file),
                bucket,
                key,
                ExtraArgs={"ContentType": content_type},
            )
            uploaded += 1

        if sample_audio is None and item["kind"] == "audio":
            sample_audio = (key, content_type)
        if sample_image is None and item["kind"] == "image":
            sample_image = (key, content_type)

        if idx % 25 == 0 or idx == len(items):
            print(f"  Progress: {idx}/{len(items)} (uploaded={uploaded}, skipped={skipped})")

    print("Verifying HEAD + presigned GET HTTP 200 on sample audio & image...")
    for sample in (sample_audio, sample_image):
        if sample:
            key, ctype = sample
            head = client.head_object(Bucket=bucket, Key=key)
            verify_presigned_get(client, bucket, key, ctype)
            print(f"  Verified OK: {key} ({head['ContentLength']} bytes, HTTP 200)")

    print(f"Done: total={len(items)}, uploaded={uploaded}, skipped={skipped}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
