#!/usr/bin/env python3
"""Seed the TOEIC Speaking datasets in seed-data/speaking through the backend Admin API.

Manual, opt-in tool: nothing runs at application startup and no SQL is executed. Every item goes through
the same validators and publish rules as the Admin UI. Re-running is safe:
  - a missing code is created;
  - an existing code keeps its data, except Part 2 images: when the stored image differs from the file in
    seed-data/speaking/images (compared by SHA-256), the new file is uploaded and attached
    (practice exercises and Draft tests). A Published test cannot be edited; it is reported instead.

Order: upload Part 2 images -> create or update 23 practice-bank exercises -> create or update 3 DIRECT tests
       (Draft) -> publish the tests (only with --publish; an existing Draft test is published on a re-run).

Usage (see docs/runbooks/speaking-seed-data.md):
    python3 scripts/seed-speaking-data.py --check                      # validate files, no network
    python3 scripts/seed-speaking-data.py --base-url http://localhost:5287
    python3 scripts/seed-speaking-data.py --base-url http://localhost:5287 --publish
Options:
    --only tests|bank        seed only the tests or only the practice bank
    --image-asset-map FILE   JSON {"images/<file>": "<assetId>"}; reuses uploaded images whose content still
                             matches the file, and records new ones
Credentials: SPEAKING_ADMIN_EMAIL / SPEAKING_ADMIN_PASSWORD environment variables, or interactive prompt.
Standard library only (Python 3.10+).
"""
import argparse
import getpass
import hashlib
import json
import os
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

DATA = Path(__file__).resolve().parent.parent / "seed-data" / "speaking"
CONTENT_FIELDS = ["rubricNotes", "modelAnswer", "passage", "imageAlt", "context", "questions", "documentTitle",
                  "documentRows", "callerIntro", "prompt"]
EXERCISE_FIELDS = ["part", "code", "topic", "difficulty", "status", "rubricNotes", "modelAnswer", "passage",
                   "imageAssetId", "imageAlt", "context", "questions", "documentTitle", "documentRows", "callerIntro",
                   "prompt"]
MAX_IMAGE_BYTES = 5 * 1024 * 1024

try:
    import certifi

    SSL_CONTEXT = ssl.create_default_context(cafile=certifi.where())
except ImportError:
    SSL_CONTEXT = ssl.create_default_context()


def load():
    tests = [json.loads(path.read_text("utf-8")) for path in sorted((DATA / "tests").glob("*.json"))]
    bank = json.loads((DATA / "practice_bank.json").read_text("utf-8"))["exercises"]
    return tests, bank


def check_image(relative):
    path = DATA / relative
    if not path.is_file():
        raise SystemExit(f"Missing image: {path}")
    data = path.read_bytes()
    if not (data[:3] == b"\xff\xd8\xff" or data[:8] == b"\x89PNG\r\n\x1a\n") or len(data) > MAX_IMAGE_BYTES:
        raise SystemExit(f"Invalid image (JPEG/PNG up to 5 MiB only): {path}")


class Api:
    def __init__(self, base_url):
        self.base = base_url.rstrip("/")
        self.token = None

    def call(self, method, path, body=None, raw=None, content_type="application/json", binary=False):
        data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
        headers = {"Accept": "application/json"}
        if data is not None:
            headers["Content-Type"] = content_type
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        request = urllib.request.Request(self.base + path, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(request, timeout=120, context=SSL_CONTEXT) as response:
                payload = response.read()
                return payload if binary else json.loads(payload.decode() or "null")
        except urllib.error.HTTPError as error:
            raise SystemExit(f"ERROR {method} {path} -> HTTP {error.code}\n{error.read().decode(errors='replace')}")
        except urllib.error.URLError as error:
            raise SystemExit(f"Cannot reach {self.base}: {error.reason}. Is the backend running?")

    def find(self, collection, code):
        query = urllib.parse.urlencode({"query": code, "pageNumber": 1, "pageSize": 100})
        page = self.call("GET", f"/api/v1/admin/speaking/{collection}?{query}")
        return next((item for item in page["items"] if item["code"].upper() == code.upper()), None)

    def download(self, asset_id):
        return self.call("GET", f"/api/v1/admin/speaking/media/{asset_id}", binary=True)

    def upload(self, path):
        boundary = uuid.uuid4().hex
        kind = "image/png" if path.suffix.lower() == ".png" else "image/jpeg"
        body = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{path.name}\"\r\n"
                f"Content-Type: {kind}\r\n\r\n").encode() + path.read_bytes() + f"\r\n--{boundary}--\r\n".encode()
        return self.call("POST", "/api/v1/admin/speaking/media/images", raw=body,
                         content_type=f"multipart/form-data; boundary={boundary}")["id"]


def main():
    parser = argparse.ArgumentParser(description="Seed TOEIC Speaking datasets through the Admin API")
    parser.add_argument("--base-url", default="http://localhost:5287")
    parser.add_argument("--publish", action="store_true", help="publish the tests after creating them")
    parser.add_argument("--check", action="store_true", help="validate the files only, no network calls")
    parser.add_argument("--only", choices=["tests", "bank"])
    parser.add_argument("--image-asset-map")
    args = parser.parse_args()

    tests, bank = load()
    for test in tests:
        for question in test["questions"]:
            if question["part"] == 2:
                check_image(question["content"]["imageFile"])
    for exercise in bank:
        if exercise["part"] == 2:
            check_image(exercise["imageFile"])
    print(f"Loaded {len(tests)} tests and {len(bank)} practice exercises; Part 2 images are valid.")
    if args.check:
        return 0

    api = Api(args.base_url)
    email = os.environ.get("SPEAKING_ADMIN_EMAIL") or input("Admin email: ")
    password = os.environ.get("SPEAKING_ADMIN_PASSWORD") or getpass.getpass("Admin password: ")
    api.token = api.call("POST", "/api/v1/auth/login", {"email": email, "password": password})["accessToken"]

    map_path = Path(args.image_asset_map) if args.image_asset_map else None
    image_ids = json.loads(map_path.read_text("utf-8")) if map_path and map_path.exists() else {}
    remote_sha = {}

    def file_sha(relative):
        return hashlib.sha256((DATA / relative).read_bytes()).hexdigest()

    def matches(asset_id, relative):
        """True when the stored asset has exactly the bytes of the seed file."""
        if not asset_id:
            return False
        if asset_id not in remote_sha:
            remote_sha[asset_id] = hashlib.sha256(api.download(asset_id)).hexdigest()
        return remote_sha[asset_id] == file_sha(relative)

    def image_id(relative):
        if relative in image_ids and matches(image_ids[relative], relative):
            return image_ids[relative]
        image_ids[relative] = api.upload(DATA / relative)
        remote_sha[image_ids[relative]] = file_sha(relative)
        if map_path:
            map_path.write_text(json.dumps(image_ids, indent=2) + "\n", "utf-8")
        print(f"  uploaded {relative} -> {image_ids[relative]}")
        return image_ids[relative]

    created = updated = skipped = 0
    not_editable = []
    if args.only != "tests":
        print(f"\n[1/2] Practice bank: {len(bank)} exercises")
        for exercise in bank:
            existing = api.find("exercises", exercise["code"])
            if existing:
                if exercise["part"] != 2 or matches(existing.get("imageAssetId"), exercise["imageFile"]):
                    print(f"  skip {exercise['code']} (already exists, up to date)")
                    skipped += 1
                    continue
                # Keep everything stored in the database; only the image changes.
                body = {key: existing[key] for key in EXERCISE_FIELDS if existing.get(key) is not None}
                body["imageAssetId"] = image_id(exercise["imageFile"])
                result = api.call("PUT", f"/api/v1/admin/speaking/exercises/{existing['id']}",
                                  {"version": existing["version"], "exercise": body})
                print(f"  updated image of {result['code']} ({result['status']})")
                updated += 1
                continue
            body = {key: value for key, value in exercise.items() if key != "imageFile"}
            if exercise["part"] == 2:
                body["imageAssetId"] = image_id(exercise["imageFile"])
            result = api.call("POST", "/api/v1/admin/speaking/exercises", body)
            print(f"  created {result['code']} (Part {result['part']}, {result['status']})")
            created += 1

    if args.only != "bank":
        print(f"\n[2/2] Tests: {len(tests)}")
        for test in tests:
            existing = api.find("tests", test["code"])
            if existing:
                detail = api.call("GET", f"/api/v1/admin/speaking/tests/{existing['id']}")
                files = {(q["part"], q["sequenceNumber"]): q["content"]["imageFile"]
                         for q in test["questions"] if q["part"] == 2}
                stale = [key for key in files if not any(
                    (q["part"], q["sequenceNumber"]) == key and matches(q["content"].get("imageAssetId"), files[key])
                    for q in detail["questions"])]
                version = detail["version"]
                if stale and detail["status"] != "DRAFT":
                    print(f"  WARNING {test['code']} is {detail['status']}: Part 2 image(s) {sorted(stale)} differ "
                          f"from the seed files but a published test cannot be edited")
                    not_editable.append(test["code"])
                elif stale:
                    questions = []
                    for q in detail["questions"]:
                        content = {key: q["content"][key] for key in CONTENT_FIELDS + ["imageAssetId"]
                                   if q["content"].get(key) is not None}
                        if (q["part"], q["sequenceNumber"]) in files:
                            content["imageAssetId"] = image_id(files[(q["part"], q["sequenceNumber"])])
                        questions.append({"part": q["part"], "sequenceNumber": q["sequenceNumber"],
                                          "content": content})
                    body = {"code": detail["code"], "title": detail["title"], "description": detail["description"],
                            "contentMode": "DIRECT", "exercises": [], "questions": questions}
                    result = api.call("PUT", f"/api/v1/admin/speaking/tests/{existing['id']}",
                                      {"version": version, "test": body})
                    version = result["version"]
                    print(f"  updated Part 2 image(s) of {test['code']} (Draft)")
                    updated += 1
                if args.publish and detail["status"] == "DRAFT":
                    published = api.call("POST", f"/api/v1/admin/speaking/tests/{existing['id']}/publish",
                                         {"version": version})
                    print(f"  {test['code']} Draft -> {published['status']}")
                elif not stale:
                    print(f"  skip {test['code']} (already exists, {detail['status']}, up to date)")
                    skipped += 1
                continue
            questions = []
            for question in test["questions"]:
                content = {key: question["content"][key] for key in CONTENT_FIELDS if key in question["content"]}
                if question["part"] == 2:
                    content["imageAssetId"] = image_id(question["content"]["imageFile"])
                questions.append({"part": question["part"], "sequenceNumber": question["sequenceNumber"],
                                  "content": content})
            body = {"code": test["code"], "title": test["title"], "description": test["description"],
                    "contentMode": "DIRECT", "exercises": [], "questions": questions}
            result = api.call("POST", "/api/v1/admin/speaking/tests", body)
            created += 1
            print(f"  created {result['code']} (Draft)")
            if args.publish:
                published = api.call("POST", f"/api/v1/admin/speaking/tests/{result['id']}/publish",
                                     {"version": result["version"]})
                print(f"  published {published['code']} -> {published['status']}")

    summary = api.call("GET", "/api/v1/admin/speaking/summary")
    print(f"\nDone: {created} created, {updated} updated (Part 2 images), {skipped} skipped.")
    if not_editable:
        print(f"Not updated (published, cannot be edited): {', '.join(not_editable)}")
    print(f"Now in the system: {summary['exercises']['total']} exercises "
          f"({summary['exercises']['published']} published), {summary['tests']['total']} tests "
          f"({summary['tests']['published']} published, {summary['tests']['draft']} draft).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
