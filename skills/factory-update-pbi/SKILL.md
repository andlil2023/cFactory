---
name: factory-update-pbi
description: Write the acceptance criteria that a cFactory run restated back to its Azure DevOps PBI, after showing the difference. Use for /factory-update-pbi <run-id>, or when the user asks to update a PBI from a factory run.
---

# factory-update-pbi

Shows the developer the acceptance criteria of a PBI next to the ones a cFactory run restated in checkable form,
and, only after the developer says yes, replaces the PBI's Acceptance Criteria field with them and adds one discussion comment.
Other people read that work item, so nothing is written without that yes.

A script does all the work, so the criteria never pass through you and are never retyped or put on a command line.
The script needs the `factory-submit` skill installed next to this one (`install.ps1` installs both).

## Steps

1. **Run id.** Take the numeric run id from the arguments (`/factory-update-pbi 42`). If none was given, ask the user for it. Never guess one.

2. **Preview.** Run the script `update-pbi.ps1`, which is in the same folder as this SKILL.md, without `-Apply`:

   ```
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<folder of this SKILL.md>\update-pbi.ps1" -Run <run-id>
   ```

   The script gets the run's proposal from cFactory, reads the work item with `az boards work-item show` (read only),
   checks that the PBI has not changed since the run was submitted, and prints the current and the proposed acceptance criteria.
   Without `-Apply` it writes nothing. Show its output to the user unchanged.

3. **Stop on failure.** On a non-zero exit, stop and show the output unchanged. Do not retry, and do not edit the work item another way.
   For example `PBI <id> changed after run #<n> was submitted. Nothing was written. Submit the PBI again.` means the user must submit the PBI again with `/factory-submit`.
   For example `Factory is not running. Start it with: cfactory start` means the user must run `cfactory start` in a terminal.

4. **Ask.** Ask the user: "Write these acceptance criteria to PBI <id>?"
   Only a clear yes from the user in this conversation counts. Anything else, or no answer, is a no.

5. **Write or not.** On yes, run the script again with `-Apply` and report its last line:

   ```
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<folder of this SKILL.md>\update-pbi.ps1" -Run <run-id> -Apply
   ```

   The script repeats the checks before it writes, so a refusal can still come; then show the output unchanged as in step 3.
   On anything other than a yes, do not run the script again and tell the user that nothing was written.

## Rules

- One run per invocation.
- Never run `az boards work-item update` yourself, and never change the work item in any other way.
- Never pass `-Apply` on the first call. Pass it only after the user's yes to the preview in this conversation.
- Never retype, shorten or improve the criteria. The script writes them exactly as the run restated them.
- Only the Acceptance Criteria field and one discussion comment are written. Never the title, description, state or any other field.
