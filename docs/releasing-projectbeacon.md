# Publishing ProjectBeacon releases

## Current bootstrap path

ProjectBeacon can release itself before the hosted Control Plane and its Release Management UI are deployed. This path does not require creating a Release in a running Beacon server and does not require changing the production server.

1. Set `<Version>` and `<InformationalVersion>` in `Directory.Build.props` to the same four-component version.
2. Merge that version change to `main` and wait for the normal CI checks to pass.
3. Create and push a Git tag that matches the version on that exact commit:

   ```bash
   git tag -a v0.7.5.12 -m "ProjectBeacon v0.7.5.12"
   git push origin v0.7.5.12
   ```

4. Do not create or publish a GitHub Release manually. The tag starts `.github/workflows/release.yml`; that workflow creates a draft GitHub Release, builds the client archives and image, verifies asset hashes, and publishes the Release only after the checks pass. The remaining image scan and protected production deployment follow the workflow gates.

The validator's explicit `--allow-bootstrap-release` option permits this tag-only flow only while the repository has no `.beacon` directory. It verifies that the two version properties match, the version has four numeric components, and the tag is exactly `v{version}`.

## Transition to Beacon-managed releases

Once ProjectBeacon's own project is configured in the deployed Control Plane and a real ReleasePrepare candidate can be created, the repository must contain `.beacon/release.json`. The workflow then uses the strict validation path: project/release/candidate identity, immutable snapshot, source projections, tag, ReleasePrepare commit ancestry, and `Beacon-Release` commit trailer are all verified. The bootstrap option does not bypass validation when `.beacon` exists.

Remove `--allow-bootstrap-release` from this repository's release workflow after the Control Plane release path is live and verified.

## Important distinction

A Git tag push and publishing a GitHub Release are not the same operation in this workflow. Publishing a GitHub Release in the UI first makes it public before client assets have been built and verified. The workflow intentionally refuses to mutate an already-published, mutable Release; only an unpublished draft can be safely resumed. Therefore, for a normal ProjectBeacon release, push the tag and let the workflow create and publish the GitHub Release itself.
