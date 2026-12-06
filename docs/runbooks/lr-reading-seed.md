# TOEIC L&R Practice Test 01 seed

The Reading dataset contains Q101–200 with answer keys and Vietnamese explanations. Part 5 has 30 questions, Part 6 has 16, and Part 7 has 54. Download [toeic-reading-v2.json from Google Drive](https://drive.google.com/file/d/109xKVHs1qYqIjgUYd0Ri4PFzD2QMXDAi/view?usp=drivesdk) and save it outside the repository. Version 2 includes three passage illustrations, stored as image objects in the `exam-media` bucket on Cloudflare R2.

The seed command reads the local JSON file from `LrSeed__ReadingDatasetPath` and writes question content and answers to PostgreSQL. Set `LrSeed__ActorUserId` to an active admin user ID in the target database. Optionally set `TOEICMASTER_SEED_ENV_FILE` to load an environment file from outside the repository. Environment variables such as `ConnectionStrings__Postgres` override settings from that file.

```powershell
$env:ConnectionStrings__Postgres = "<target database connection>"
$env:ConnectionStrings__Redis = "<redis connection>"
$env:LrSeed__ReadingDatasetPath = "C:/path/to/toeic-reading-v2.json"
$env:LrSeed__ActorUserId = "<active admin user ID>"
$env:TOEICMASTER_SEED_ENV_FILE = "C:/path/to/.env"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The command above creates 49 published Reading Practice items containing 100 questions, with one item per exam block. This path works independently of Listening. With version 2, the seeder checks and registers the three R2 images. A rerun fills missing images on existing seed-created Practice items and preserves any images already assigned. The original version 1 file still works without R2.

To merge Reading with an existing Listening revision in the target database, set `LrSeed__ListeningRevisionId` to the revision with Q1–100 and run the same command.

```powershell
$env:LrSeed__ListeningRevisionId = "<revision ID with Listening Q1–100>"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The source Listening revision needs a complete score profile, playable R2 audio for every Listening block, Part 1 pictures, and any additional assets required by its questions. Upload images and audio to the `exam-media` bucket and register their object keys through the exam media flow. The seed checks that the registered keys exist in R2. Practice accepts one image per block. The exam and Practice reuse these keys, and the API resolves them to signed URLs for learners.

A successful merge publishes the 200-question exam as `TOEIC-LR-PRACTICE-01` and creates the corresponding 54 Listening Practice items, bringing the combined Practice bank to 103 items. The seed builds separate question records for the exam and Practice. For an already-published seed exam, merging with version 2 adds missing illustrations in a new published revision when there is no draft. Existing attempts keep their original revision.

| Part and questions | Illustration | R2 object key in `exam-media` |
| --- | --- | --- |
| 6, Q143–146 | Library reading room | `exam-media/seed/toeic-lr/reading/v2/library-q143.png` |
| 7, Q153–154 | Hotel lobby | `exam-media/seed/toeic-lr/reading/v2/hotel-q153.png` |
| 7, Q176–180 | Conference room | `exam-media/seed/toeic-lr/reading/v2/conference-q176.png` |

## Collins Reading Practice

The shared Drive folder `Listening & Reading tests` contains `Collins-Reading-Practice-seed.zip`. Extract `collins-reading-practice.json` from that bundle. The original passage images are already in the `exam-media` bucket on Cloudflare R2 under `exam-media/seed/toeic-lr/reading/collins-adapt-01/`.

Validate the dataset locally before importing it.

```powershell
python scripts/seed-collins-reading-practice.py --dataset "C:/path/to/collins-reading-practice.json"
```

Set `TOEICMASTER_ADMIN_TOKEN` in the process environment to a valid admin JWT. Run the command against a backend configured for the bucket above.

```powershell
python scripts/seed-collins-reading-practice.py --dataset "C:/path/to/collins-reading-practice.json" --api-base "https://api.example.com" --apply
```

This workflow creates 49 standalone Practice items with 100 questions. The API stores their R2 object keys and resolves them to signed URLs for learners. Existing item codes are skipped. Add `--draft` to create draft items for review. Listening and exam revisions are handled separately.
