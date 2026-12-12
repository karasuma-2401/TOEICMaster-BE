# Demo Learner Profile Data

The CNPMCS-83 dataset provides synthetic learner activity at 29, 24, 19, 13, 7 and 1 days before a UTC anchor.
It contains six full attempts each for Listening & Reading, Speaking and Writing, two eight-card custom decks, 64 card progress records and eight match records.
L&R scores are computed using the selected exam's score profile.
Speaking transcripts and Writing answers are authored examples, not recordings, provider output or model answers from the selected tests.
Writing review snapshots remain private under the normal API contract.

This bundle does not publish tests or distribute their media.
It requires a compatible checkout of TOEICMaster-BE, a configured backend runtime and an already-migrated PostgreSQL database containing published tests for all three skills.

## Run From a Bundle

Extract the whole archive, read `demo-profile-seed-data.md`, and set `TOEICMASTER_SEED_ENV_FILE` to your private configuration file outside the bundle.
Run the script from the extracted directory and pass your backend repository root.

```sh
bash run-seed.sh /path/to/TOEICMaster-BE
```

```powershell
./run-seed.ps1 -RepositoryRoot 'C:\path\to\TOEICMaster-BE'
```

`manifest.json` lists the SHA-256 digest and byte count of every payload file.
Never add environment files, login credentials, database exports or local logs to the bundle.

## Dataset Changes

Preserve attempt keys and deck slugs when revising a dataset that has been used before.
The seed uses those keys to skip existing records, not to update them.
Custom deck slugs are unique across the database, so use a separate target database or change all corresponding slugs for an additional demo learner.
The backend checkout includes `scripts/package-demo-profile-bundle.py --check` for offline validation.
