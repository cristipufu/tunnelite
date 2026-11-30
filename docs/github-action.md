# GitHub Action

The composite action at `.github/actions/tunnel` downloads a pinned Tunnelite release, checks `SHA256SUMS`, and runs a public tunnel with `--json`. It does not enable pairing or `tunnelite acp`.

Pin `version` to a release. The process keeps running for the rest of the job, and the runner stops it when the job ends.

```yaml
name: Preview
on: workflow_dispatch
jobs:
  preview:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-node@v4
        with:
          node-version: 22
      - run: npm ci && npm run build && npm start &
      - id: tunnel
        uses: cristipufu/tunnelite/.github/actions/tunnel@v1.0.0
        with:
          port: 3000
          version: 1.0.0
      - run: echo "Public URL ${{ steps.tunnel.outputs.url }}"
```

Use a real release tag for both the action ref and `version`. Pass an optional `name` only on persistent self-hosted runners where you want to reuse a saved desktop profile across runs.

From a checkout of this repository the action path is `./.github/actions/tunnel`.
