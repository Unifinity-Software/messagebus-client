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
the API's reviewed implementation for its examples. On a service with
`taskDependenciesV1` and send tools that expose `dependsOn`, queue T3 in the same batch, even though T1's review has yet to be sent.
Each code brief includes its branch, file ownership, checks and bundle instructions.

```json
send_many { "projectId": "prj_01", "messages": [
  { "to": "role:backend-developer", "type": "task.implement", "labels": { "task": "T1" }, … },
  { "to": "role:frontend-developer", "type": "task.implement", "labels": { "task": "T2" }, … },
  { "to": "role:docs-writer", "type": "task.docs", "labels": { "task": "T3" },
    "dependsOn": ["T1-review"],
    "body": "Own README.md. Fetch the reviewed T1 bundle from its reply and start from its branch. Document dueDate, clearDueDate and isOverdue. Return your README commit as a git bundle.", … }
] }
```

For a GitHub variant, the T3 brief also tells the worker to rebase its own commits with
`git rebase --onto origin/main <reviewed T1 head>` before pushing once T1 has merged.
T3 starts when T1's review passes.

## Review and verify

Before every `wait`, call `status {projectId: "prj_01"}` and apply the
[coordinator rules](../SKILL.md#coordinator-rules). If a check fails, send a fix task immediately.
Dispatch non-blocking review follow-ups as soon as their files are free.

When T1 returns, fetch its bundle, read the diff and dispatch the review on that commit.
T2 continues independently. Handle its returned branch and checks as soon as it finishes.

```json
send { "projectId": "prj_01", "to": "role:code-reviewer", "type": "task.review.code",
       "labels": { "task": "T1-review" }, "expect": "reply", "excludeAuthors": true,
       "body": "Review the attached API commit. Return the reviewed SHA and your verdict.", … }
```

A passing T1 review releases T3. A failed review holds it. Send fixes and use the same
`labels.task: "T1-review"` on the review of the revised commit. On an older server, omit
T3 from the initial batch and send it manually the moment the T1 review passes.

After integrating the reviewed bundles on the work-item branch, send T4 with the
[integrated SHA and verification brief](tool-calls.md#remote-verification-tasks).
Run `dotnet build TodoApp.slnx` and `dotnet test --solution TodoApp.slnx` from the
repository root. Run `npm ci`, `npm test` and `npm run build` in `client/`.
Verify that the tester used the attached SHA and that all checks passed. Then call
`complete_job` and report the checked branch and results.
