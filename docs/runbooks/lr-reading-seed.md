# TOEIC L&R Practice Test 01 seed

The original Reading dataset contains Q101–200 with answer keys and Vietnamese explanations. Part 5 has 30 questions, Part 6 has 16, and Part 7 has 54. The passages are text. Download [toeic-reading-v1.json from Google Drive](https://drive.google.com/file/d/1X8X0lKqFnSZuXlU98N0bsChhc5ZzeQ_X/view) and save it outside the repository.

The seed command reads the local JSON file from `LrSeed__ReadingDatasetPath` and writes question content and answers to PostgreSQL. Set `LrSeed__ActorUserId` to an active admin user ID in the target database. Optionally set `TOEICMASTER_SEED_ENV_FILE` to load an environment file from outside the repository. Environment variables such as `ConnectionStrings__Postgres` override settings from that file.

```powershell
$env:ConnectionStrings__Postgres = "<target database connection>"
$env:ConnectionStrings__Redis = "<redis connection>"
$env:LrSeed__ReadingDatasetPath = "C:/path/to/toeic-reading-v1.json"
$env:LrSeed__ActorUserId = "<active admin user ID>"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The command above creates 49 published Reading Practice items containing 100 questions, with one item per exam block. This path works independently of Listening and needs no R2 connection. To merge Reading with an existing Listening revision in the target database, configure the application for R2, set `LrSeed__ListeningRevisionId` to the revision with Q1–100, and run the same command.

```powershell
$env:LrSeed__ListeningRevisionId = "<revision ID with Listening Q1–100>"
$env:TOEICMASTER_SEED_ENV_FILE = "C:/path/to/.env"
dotnet run --project src/TOEICMaster.Api --no-launch-profile -- --seed-lr-reading
```

The source Listening revision needs a complete score profile, playable R2 audio for every Listening block, Part 1 pictures, and any additional assets required by its questions. Upload images and audio to the `exam-media` bucket and register their object keys through the exam media flow. The seed checks that the registered keys exist in R2. Practice accepts one image per block. The exam and Practice reuse these keys, and the API resolves them to signed URLs for learners.

A successful merge publishes the 200-question exam as `TOEIC-LR-PRACTICE-01` and creates the corresponding 54 Listening Practice items, bringing the combined Practice bank to 103 items. The seed builds separate question records for the exam and Practice. Repeating the command preserves the published exam and existing Practice items.
