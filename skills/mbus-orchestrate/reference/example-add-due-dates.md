# Worked example

The user runs `orchestrate samples/work-items/add-due-dates.md` and chooses to orchestrate
in this session on their own runners. The sample app has no GitHub remote, so each code
task returns a git bundle. The sample files are separate from the client repository.

## Plan and dispatch

Read the work item, repository and any workflow instructions. Use `find_job`, `ensure_job`
and `directory` to claim the job and find eligible runners. Save the plan with `ensure_job`
and show the checklist. This example assumes the plan already has design sign-off and
the API and frontend briefs both specify the same due-date fields and behavior.

| Task | Role | Files or input |
| --- | --- | --- |
| T1 Due-date API and tests | backend-developer | Server and API tests |
| T2 Due-date UI and tests | frontend-developer | Client and UI tests |
| T3 Document the API | docs-writer | README.md, using the reviewed T1 branch |
| T1-review Review the API | code-reviewer | T1's returned commit |
| T4 Verify the integrated change | tester | Final integrated commit |

T1 and T2 have separate files and a shared contract, so they start together. T3 needs
the API's reviewed implementation for its examples. When [dependency gating](tool-calls.md#parallel-tasks)
is available, queue T3 in the same batch. Otherwise use the [manual dispatch fallback](tool-calls.md#manual-dispatch-fallback).
Use the fallback also if T3 needs the reviewed bundle attached.
Each code brief includes its branch, file ownership, checks and bundle instructions.

```json
send_many { "projectId": "prj_01", "messages": [
  { "to": "role:backend-developer", "type": "task.implement", "title": "T1 Due-date API and tests", "labels": { "task": "T1" }, … },
  { "to": "role:frontend-developer", "type": "task.implement", "labels": { "task": "T2" }, … },
  { "to": "role:docs-writer", "type": "task.docs", "labels": { "task": "T3" },
    "dependsOn": ["T1-review"],
    "body": { "summary": "Document the due-date API", "details": "Own README.md. Find the T1 and T1-review threads by the labels in their titles in status {projectId}. Get the T1 bundle ID and the successful T1-review's reviewed SHA with status {threadIds: [...]}. Use fetch_attachment with T1's thread and attachment ID. Verify the bundle head matches the reviewed SHA and start there. Document dueDate, clearDueDate and isOverdue. Return your README commit as a git bundle." }, … }
] }
```

If T1 pushes to GitHub, name its branch in the T3 brief and tell the worker to start at the reviewed SHA
on that branch. Once T1 merges, T3 rebases its commits with `git rebase --onto origin/main <reviewed T1 head>`
before pushing.

## Review and verify

Before every `wait`, call `status {projectId: "prj_01"}` and apply the
[coordinator rules](../SKILL.md#coordinator-rules). If a check fails, send a fix task immediately.
Dispatch non-blocking review follow-ups as soon as their files are free.

When T1 returns, fetch its bundle, read the diff and dispatch the review on that commit.
T2 continues independently. Handle its returned branch and checks as soon as it finishes.

```json
send { "projectId": "prj_01", "to": "role:code-reviewer", "type": "task.review.code",
       "title": "T1-review Review the API", "labels": { "task": "T1-review" }, "expect": "reply", "excludeAuthors": true,
       "body": { "summary": "Review the due-date API", "details": "Review the attached API commit at <sha>. Return the reviewed SHA and findings. Settle as failed if any finding blocks, or succeeded if the SHA clears review." },
       "attach": [ { "format": "git-bundle", "path": "<repo>", "branch": "<T1 branch>", "expectedHead": "<sha>" } ] }
```

A successful T1 review releases T3. A review settled as `failed` keeps T3 queued with
`prerequisite-failed`. Send fixes and reuse `labels.task: "T1-review"` so a successful review
of the revised SHA releases T3. Keep the T1 label in fix task titles so T3 can find the
bundle for the revised SHA.

After integrating the reviewed bundles on the work-item branch, send T4 with the
[integrated SHA and verification brief](tool-calls.md#remote-verification-tasks).
Run `dotnet build TodoApp.slnx` and `dotnet test --solution TodoApp.slnx` from the
repository root. Run `npm ci`, `npm test` and `npm run build` in `client/`.
Verify that the tester used the attached SHA and that all checks passed. Then call
`complete_job` and report the checked branch and results.
