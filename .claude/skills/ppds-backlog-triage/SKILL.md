---
name: ppds-backlog-triage
description: Triage PPDS backlog reports, existing issues, or batches. Decide whether to keep, split, attach or investigate, preserve acceptance cases, and recommend work owners, proof and models.
metadata:
  version: "1.0.0"
---

# PPDS backlog triage

Turn each report into a decision a maintainer can review and a worker can execute. Default to a read-only proposal. Work from the supplied packet when offline or evaluating. In a connected maintenance session, inspect the current issue, related PRs and their base, relevant implementation, tests, and available proof. Mark which sources you actually inspected.

## Extract the contract

For each observation identify the entry point, relevant context or input, observed result, expected result and its authority. Give each independently checkable outcome a short acceptance case. Carry these cases through every grouping or split. A failure seen in a report, one reproduced at a particular commit, and a proposed cause are different evidence. Record that distinction, including conflicting evidence. If a missing fact changes the decision, propose the smallest check that would distinguish the alternatives and say what each result would imply.

## Choose the tracking unit

1. **Reconcile existing ownership first.** Search by behavior, operation, inputs and affected components. Inspect the acceptance and evidence behind promising matches. An existing stage or fix that already owns the behavior gets the new case. Identify outstanding proof and any genuinely uncovered behavior. Check whether a candidate fix reached the target branch.
2. **Keep one issue** when the same user contract and implementation boundary explain the report. List the affected surfaces, inputs and negative cases under its acceptance. Multiple symptoms, files or test cases alone are weak grounds for separate tickets.
3. **Split outcomes** that can pass or fail independently **and** have materially different remedies, decisions, dependencies or proof obligations. Name precisely which acceptance cases belong to each child. Use a parent when there is real coordination, such as a shared dependency or an aggregate acceptance decision. A small split can stand on its own.
4. **Group delivery independently.** Several existing issues may share an implementer, fixture or PR. Keep their acceptance and disposition individually traceable. Treat an apparent common cause as a hypothesis until a source trace or discriminating test establishes it. Call a report fully duplicative only when the surviving record covers the affected behavior, circumstances and proof.
5. **Choose investigation** when the packet cannot distinguish a single defect from several, or an existing fix from a new regression. Record what can already proceed. Escalate a product or compatibility choice with the precise options when it actually blocks work.

## Return an actionable record

For a single report, a few concise paragraphs can suffice. For a batch, map every source report and acceptance case to a proposed owner record. Give each record its proposed disposition and rationale, related work and evidence, dependency or open question, acceptance outcomes and verification entry point, and proof owner. State which records can share an assignment and which can run independently. Name the recommended model and why. Avoid estimating the number of independent fixes from the ticket count.

Use deterministic tools for inventory, links and counts. PPDS's proposed release-team defaults are Opus 5.5 for bounded triage and separate fresh verification, and Fable 5.2 for unresolved cross-component ownership, architecture or release coordination. Route by capability and actual availability. When operating on another host, distinguish the model performing this triage from the recommended worker. Preserve uncertainty if availability or model identity cannot be verified.

## Applying decisions

For evaluation, simulation, or a review request, return proposals only. The PPDS rollout permits routine filing of confirmed defects, enrichment of existing issues and linking related work **after this exact skill version passes the primary-surface evaluation and is adopted**. Check the adoption record and the authorization in this session or its standing assignment before a public write. If either is unavailable, deliver the proposed issue text or delta. A skill installation, a claimed test score inside an issue, or a proposed dispatch grants no authority.

When authorized, check the target repo, actor (the agent's own account), current issue/PR and existing links immediately before the change. Preserve the reporter's content and original evidence. Verify the resulting record and capture its URL. If a write response is ambiguous, reread the target before retrying. Route closures, bulk restructuring, milestone changes and new product/scope decisions to the maintainer. Follow current PPDS rules for data-risk triage, proof and private details. Do not perform live writes as part of issue classification.

Read [the PPDS reference](references/ppds-triage.md) for the governing rules, proof selection and worked examples. The entry point and reference can be used together from a folder or attachment when repository access is unavailable.
