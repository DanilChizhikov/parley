# Pull request review

The `pr-review.yml` workflow is triggered by a standalone PR comment from a user with write, maintain or admin access:

* `@review` — initial review using FreeLLM, with DeepSeek as a fallback when configured.
* `@deepseek-review` — initial review using DeepSeek only.
* `@free-review` or `@review-free` — initial review using FreeLLM only.
* `@review-retry` — re-review of findings from the previous report and the new fixes.
* `@review-retry-free` — re-review using FreeLLM only.

For DeepSeek, set the repository secret `DEEPSEEK_PR_REVIEW_TOKEN`. Optional repository variables: `DEEPSEEK_PR_REVIEW_MODEL`, `DEEPSEEK_PR_REVIEW_EFFORT`.

For FreeLLM, set the secret `FREELLMAPI_TOKEN` and the variable `FREELLMAPI_URL` to the API base URL, including `/v1` if the service requires it. The handler appends `/chat/completions`. Optional variable: `FREELLMAPI_MODEL`.

The automation files must be in the repository's default branch. The handler and prompts are loaded from that branch; Git retrieves the PR commits for reading without executing PR code. The contents of reviewed files are sent to the configured review provider. Secrets and variables are configured in GitHub; their presence is not checked locally.

The comparison base is the merge-base with the PR's target branch. Re-review uses the latest published report and its SHA and separately checks fixed, withdrawn and outstanding findings. Confirmed findings undergo additional validation before publication; a re-review always undergoes this validation. Automatic merging is not supported.

The package context is in `context.md`; review criteria are in `review.md` and `retry.md`; final validation is in `validate.md`. The `package.json` file is read on every run. Update the context when the architecture or dependencies change.

## Documentation language

Write repository documentation, changelogs and non-protocol review instructions in English. Preserve literal strings required by an output contract, localization resources and test fixtures. The automated reviewer still publishes reports in Russian; its fixed Russian headers, status labels and messages are protocol literals and must not be translated independently of the review implementation.


Verify the handler locally without calling the providers:

```sh
node --test .github/review/review.test.cjs
```
