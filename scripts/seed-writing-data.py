#!/usr/bin/env python3
"""Validate/upload the local CNPMCS-81 bundle; binary assets stay outside git.

Uses the same boto3/python-dotenv dependencies as upload-lr-listening-media.py.
Run --check without dependencies or network. --upload verifies every R2 object
by SHA-256; existing objects with different content are never overwritten.
Database creation/publishing is a separate opt-in --seed-writing application command.
"""
import argparse
import hashlib
import importlib.util
import json
import sys
from pathlib import Path

PREFIX = "seed/toeic-writing/cnpmcs-81/"


def load_bundle(directory):
    root = Path(directory).resolve()
    data = json.loads((root / "writing-dataset.json").read_text(encoding="utf-8"))
    if data.get("version") != 1 or len(data.get("tests", [])) != 3:
        raise ValueError("Expected version 1 and exactly three tests.")
    codes, images, hashes = set(), set(), set()
    for test in data["tests"]:
        if test["code"] in codes:
            raise ValueError("Duplicate test code.")
        codes.add(test["code"])
        questions = test["questions"]
        if [q["part"] for q in questions] != [1] * 5 + [2] * 2 + [3]:
            raise ValueError("Each test must have ordered 5/2/1 questions.")
        for q in questions:
            if q["code"] in codes or not q.get("rubricNotes") or not q.get("modelAnswer"):
                raise ValueError("Question codes must be unique and include rubric/model answer.")
            codes.add(q["code"])
            if q["part"] == 1:
                key = q["imageObjectKey"]
                if not key.startswith(PREFIX) or ".." in key or key in images:
                    raise ValueError("Expected 15 distinct safe Writing image object keys.")
                images.add(key)
            elif q["part"] == 2:
                if any(not q.get(k) for k in ("sender", "recipient", "subject", "emailBody", "directions")):
                    raise ValueError("Incomplete email task.")
            elif q["minimumWordCount"] != 300 or len(q["modelAnswer"].split()) < 300:
                raise ValueError("Each opinion essay must include a model answer of at least 300 words.")
    media = data["media"]
    if len(media) != 15 or {m["objectKey"] for m in media} != images:
        raise ValueError("Image manifest does not match Part 1 questions.")
    for item in media:
        path = (root / item["relativePath"]).resolve()
        if not path.is_relative_to(root):
            raise ValueError("Media path escapes the bundle.")
        content = path.read_bytes()
        digest = hashlib.sha256(content).hexdigest()
        if not content.startswith(b"\xff\xd8\xff") or not 0 < len(content) <= 5 * 1024 * 1024:
            raise ValueError("Expected JPEG media up to 5 MiB.")
        if digest != item["sha256"] or len(content) != item["byteSize"] or digest in hashes:
            raise ValueError("Media checksum/size mismatch or duplicate image.")
        hashes.add(digest)
        if any(not item.get(k) for k in ("sourcePage", "author", "license")):
            raise ValueError("Missing photo attribution.")
    return data


def upload(directory, env_file, data):
    # Reuse the repository's established storage configuration aliases/client.
    spec = importlib.util.spec_from_file_location("listening_upload", Path(__file__).with_name("upload-lr-listening-media.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    client = module.create_s3_client(module.load_env_config(Path(env_file)))
    from botocore.exceptions import ClientError

    bucket = "writing-images"  # IWritingImageStore uses this bucket.
    try:
        client.head_bucket(Bucket=bucket)
    except ClientError as error:
        if str(error.response["Error"]["Code"]) not in ("404", "NoSuchBucket", "NotFound"):
            raise
        client.create_bucket(Bucket=bucket)
    for item in data["media"]:
        key = item["objectKey"]
        try:
            response = client.get_object(Bucket=bucket, Key=key)
        except ClientError as error:
            if str(error.response["Error"]["Code"]) not in ("404", "NoSuchKey", "NotFound"):
                raise
            content = (Path(directory) / item["relativePath"]).read_bytes()
            client.put_object(Bucket=bucket, Key=key, Body=content, ContentType="image/jpeg",
                              Metadata={"sha256": item["sha256"]}, IfNoneMatch="*")
            response = client.get_object(Bucket=bucket, Key=key)
        with response["Body"] as body:
            digest = hashlib.sha256(body.read()).hexdigest()
        if digest != item["sha256"] or response["ContentLength"] != item["byteSize"] or response["ContentType"] != "image/jpeg":
            raise ValueError(f"R2 content differs from manifest: {key}")
        print(f"Verified {key}")
    print("Verified all 15 R2 photos by SHA-256; no credentials or signed URLs saved.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle-dir", required=True)
    parser.add_argument("--env-file", default=str(Path(__file__).resolve().parents[1] / ".env"))
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--check", action="store_true")
    action.add_argument("--upload", action="store_true")
    args = parser.parse_args()
    data = load_bundle(args.bundle_dir)
    print("Validated: 3 tests, 24 questions (15/6/3), 15 unique photos, 24 reusable bank items.")
    if args.upload:
        upload(args.bundle_dir, args.env_file, data)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # SDK/network exception messages can contain signed request URLs.
        print(f"Writing bundle operation failed ({type(error).__name__}). Check configuration, permissions and bundle files.", file=sys.stderr)
        sys.exit(1)
