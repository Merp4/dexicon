# rankbench

The tool and scripts behind the ranking experiments in `docs/benchmarks.md` ("Keyword weighting, title framing and a
reranker (2026-12-24)"). `rankbench` is a .NET console project outside `Dexicon.slnx`. Run it against a scratch copy of a
Qdrant collection only: `build-sat`, `build-title` and `backfill-sparse` write vectors, and `backfill-sparse` also writes the
`sparse_weighting` payload. The commands, arms and environment variables are listed in the header of `Program.cs`.

## Arms

| Arm | Dense vector | Sparse vector | Other |
| --- | --- | --- | --- |
| `base` | `dense` | `sparse` | the production hybrid query, sent over REST |
| `prod` | the store's own `SearchAsync` | | `RANKBENCH_EXACT` does not apply |
| `sat` | `dense` | `sparse_sat` | |
| `title` | `dense_title` | `sparse` | |
| `sattitle` | `dense_title` | `sparse_sat` | |
| `symbol` | `dense` | `sparse` | adds a fixed amount for a chunk whose `symbols` payload holds an identifier in the query |

`rerank.py` writes a further arm, `rerank`, from the top 50 of `base`.

## Input layout

The Python scripts take one directory (`<rankbench dir>`) as their first argument and read these files from it:

- `queries.jsonl`: one JSON object per line with `id`, `corpus`, `query`, and for `run` also `corpusIds` and `setIds`.
- `runs/<arm>.jsonl`: the output of `rankbench run <arm> <queries> <out> <k>`, one line per query with its `hits`.
- `pool.jsonl`: written by `pool.py`, one pooled result per line with an `item` id.
- `corpora.json`: an object mapping each `corpus` name in `queries.jsonl` to a description of the corpus, shown to the grader.
- `judge/`: the batches (`<phase>-batch<NN>.md`) written by `pool.py`, `rebatch.py` and `second.py`, `BRIEF.md` for the grader, and
  the grader's `grades-<phase>-batch<NN>.json` files (`grades-second-...` for the second grader).

## Scripts

| Script | Use |
| --- | --- |
| `pool.py <dir> <size> <phase> <arm>...` | pool the arms' top 10 into blind batches |
| `rebatch.py <dir> <size> <phase>` | batch the pooled items no grades file covers |
| `second.py <dir> <size> <phase>` | draw a seeded 15% sample of the graded items for a second grader |
| `check_grades.py <judge dir>` | validate each grades file against its batch; exit 1 on a missing, unreadable or malformed file |
| `score.py <dir> [arm...]` | nDCG@10 and success@3 per arm, with a bootstrap interval on the difference from `base` |
| `rerank.py <model dir> <queries> <base50> <out> [k]` | rerank the top 50 of `base` with a cross-encoder |
| `compare_backfill.py <backfilled REST url> <bench REST url> <collection>` | compare the backfilled `sparse` with `sparse_sat` on another instance |

Run each with `python -I`. Queries and grades are not in the repository.
