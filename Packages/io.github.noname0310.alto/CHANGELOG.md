# Changelog

## 0.0.48

- **Simplify Unused State Logic** can now remove groups of Animator layers that control one another when their weights always stay at zero. This removes leftover hand poses and their unused parameters after mobile builds filter out the Contacts that trigger them.
- Remove redundant startup Tracking commands only when a retained layer already sets the same tracking channels in every reachable state. Preserve tracking changes on state re-entry, Parameter Drivers, animation events and controls from synced layers.

## 0.0.47

- Preserve animations, facial expressions and removal masks through AAO mesh merges, BlendShape renaming and freezing. ALTO tracks which inputs contribute to each merged shape so it can safely optimize the result.
- Keep the original pose for **AAO Remove Mesh In Box** and preserve the exclusion masks used by **Prefabulous Generate Twist Bones**.
- Update AAO mask, UV tile and Toon Lit material selections when ALTO removes earlier material slots.
- Remove BlendShapes that no longer affect any vertices after Meshia simplification when the whole avatar is in scope and no explicit exclusions apply.

## 0.0.46

- Fix a build issue where early BlendShape optimization could leave unwanted triangles on an avatar. ALTO now preserves the BlendShapes needed by **AAO Remove Mesh By BlendShape** until AAO has used them, including through nested mesh merges.

## 0.0.45

- Preserve animations that keep **Update When Offscreen** disabled on VRChat avatars, including after a mesh merge. This keeps fixed bounds in effect when the client would otherwise recalculate them and hide visible meshes.
- Speed up Windows shader analysis by reusing preprocessed source and equivalent graphics tier results. ALTO still validates each generated material layout.
- Skip unnecessary lightmap variant checks in Windows SDK builds when an additive editor preview contains only temporary objects with no lighting dependencies.

## 0.0.44

- Speed up material merging by sharing shader directive analysis across passes with identical source. ALTO still checks each shader stage, graphics API, lighting configuration and material keyword set separately.
- Reduce the time spent rewriting material properties by finding numeric property reads in a single scan. Macro parameters that shadow a property keep their original meaning.

## 0.0.43

- Fix missed constant BlendShape baking when a fixed selection always enters the default state and cannot leave it. This includes Modular Avatar Shape Changer setups that generate an empty fallback state. Toggles that can still change keep their animation.
- Extend **Remove Permanently Hidden Geometry** to triangles with a single permanently hidden corner when every relevant Windows D3D vertex program preserves the NaN in a screen coordinate.
- Add **Assume NaN Positions Hide Triangles** to **Mesh Optimization Policy**. The Mobile template enables it. The Common template and standalone components leave it off. Disable it for shaders or GPUs that can turn a NaN position into visible geometry.
- Speed up Play Mode entry on Windows D3D11 by checking the current scene and generated material settings before validating lighting and instancing variants. Cache pass declarations and reuse scalar type information across material rows.

## 0.0.42

- Add **Share Streaming Textures** under **Optimize Texture Storage**. It is on by default and shares textures with identical mip data, format, sampling settings and streaming priority. Turn it off to let renderers request mip levels independently.
- Reduce duplicate assets in avatar bundles by sharing exact texture copies on eligible particle surfaces and renderers with property blocks. **Share Equivalent Materials** can then reuse a single material when all its settings match.
- Reuse verified Direct3D shader layouts across avatars and editor sessions. Skip redundant preprocessing on cache hits and replace damaged cache entries after successful analysis.
- Avoid unnecessary shader recompilation when Unity saves another avatar's generated shaders during a Windows SDK build.

## 0.0.41

- Add **Allow Shader-Based Culling** and **Allow Blended Material Order Changes** to the Mesh Optimization Policy. Both are off by default. Enable them separately when fewer material slots justify extra GPU work or changes where surfaces overlap.
- Add **Ignored Material Tags** for specific private override tags. Standard render and fallback tags remain protected. Merged renderers keep only the permissions shared by their inputs.
- Improve shader analysis for imported passes, sampler access and vertex colors. **Minimize Material Slots** can now route compatible static cubemaps through one draw while preserving each material's sampling and HDR decoding.
- Let texture processors reserve smaller native fallback images when sharing textures across separate draws. Count each fallback once and retain the original texture if any reader still needs it.
- Track Contact Advanced Parameters for Constant, OnEnter and Proximity receivers. Disable an output group only after proving every channel unused. Keep Material Contacts independent.
- Apply the native face tracking limit to the first 16 mesh slots before filtering invalid or duplicate entries, so cleanup cannot activate a previously ignored mesh.

## 0.0.40

- Add opt-in **Merge Compatible Materials** for Windows avatars using Direct3D 11. Choose whether to prioritize performance or minimize material slots. ALTO checks render state, animation, shader inputs and VRChat fallback properties before combining draws.
- Share compatible textures, samplers and shader defaults. Check texture binding limits and split groups when necessary. Imported `UsePass` entries now account for the passes actually selected and their inherited state.
- Reduce first-build shader validation work for supported Windows SDK builds. Reuse verified stages across edits and keep generated shader identities stable so Unity can reuse compiled variants on repeat builds.
- Improve mesh merging when a different primary material can preserve all animated properties. Keep independent material swaps on separate slots.
- Add **Allow External Render Queue Changes** and **Allow Repeated Pass Reordering** to Mesh Optimization Policy. Both are off by default. They can change how overlapping surfaces draw.
- Add **Optimize Cumulative BlendShapes** to reduce the number of simultaneously active shapes as deformations accumulate. It is enabled by default, requires both rounding permissions and limits the increase in sparse frame data to 10% per sequence.
- Extend **Merge Proportional BlendShapes** to compatible multi-frame shapes. Channels with identical weight curves and frame positions can keep their original final frame below 100 with Unity's legacy clamping on or off.
- Add integration with optional texture processors such as TENOR. They can reuse ALTO's material and animation analysis, plan atlas pages after mesh reduction and cache encoded texture blocks. The Advanced installer exposes the page limit when supported.
- Skip empty renderers during material packing and atlas checks. Keep framebuffer captures separate when merging draws.

## 0.0.39

- Fix missed visibility optimizations after freezing clothing toggles. ALTO can now prove that an intermediate FX parameter stays constant when unrelated layers change weight.
- **Bake Constant Visibility** now recognizes a fixed default state when the first guaranteed Entry transition selects it and no transition can leave it. This lets ALTO remove hidden meshes and merge compatible visible meshes.
- **Bake Initial Visibility** now accounts for immediate startup transitions and full-weight FX overrides when the final visibility differs from the scene value.

## 0.0.38

- Merge eligible corrective BlendShapes driven by the same animation after mesh assembly, even when an earlier mesh edit lost the original shape mapping. ALTO checks the current animation and respects optimization scope and exclusions.
- Preserve the order of position, normal and tangent contributions when strict precision or native vertex readers require an exact result. Keep shapes separate when a merge would change that order.

## 0.0.37

- Inline eligible binary FX relays by default. Turn off **Inline Binary Switches** in Trace And Optimize Animator to preserve the relay delay.
- Expose editor APIs for switch analysis, binary clip placement and generating compatible BlendShape layers without running the avatar optimizer.

## 0.0.36

- Merge matching zero-default BlendShapes driven by identical curves while retaining their original reset value.
- Preserve independent weights when a Direct Blend Tree can amplify the previous output with Write Defaults off.

## 0.0.35

- Fix a **Material Atlas** build failure when the VRChat SDK resumes a multi-platform upload immediately after switching platforms. ALTO now checks TexTransTool's compute resources when atlas packing begins, so a ready backend can proceed before the next Editor update.
- Report a specific error if TexTransTool is still initializing. Keep the existing readiness checks for starting a new build analysis.
- Add regression tests for the **Preserve** and **Chain** atlas policies during platform switches.

## 0.0.34

- Speed up repeated shader analysis in **Remove Unused Material Resources** and mesh optimization. ALTO now remembers when identical inputs reach a fixed analysis limit or the compiled shader cannot identify a unique resource binding.
- Keep affected resources and meshes. Retry temporary failures and recheck changed shader sources, material constants, keywords and analysis budgets.
- Add regression tests for cache invalidation, shared materials, animated inputs and sampler bindings.

## 0.0.33

- Expand **Optimize Zero Reset Animations** into **Merge Proportional BlendShapes**. Existing avatars keep their enabled or disabled setting.
- Merge BlendShapes that the same clips control in proportion to their default weights, including clips that restore those defaults. Preserve independent controls, curve timing, weighted tangents and Write Defaults behavior.
- Keep channels separate when additive animation, unnormalized Direct Blend Trees or curve overshoot could change the result. Respect the Optimization Policy settings for numerical differences.
- Add regression tests for left and right eye controls, layer transitions, clip duration and migration of existing settings.

## 0.0.32

- Resolve animation bindings from the Animator's actual avatar root, including nested armatures, while keeping root Animator parameter curves bound to their owning component.
- Preserve relative clip, material-swap and Avatar Mask paths through NDMF serialization, including shared source clips and repeated optimization boundaries.
- Retain and validate animation binding roots without applying animated defaults. Preserve existing optimization behavior for ordinary avatar-root controllers.
- Add regression coverage for nested and inactive rigs, removed Avatar assignments, shared clips, missing targets, masks and animation-path relocation.

## 0.0.31

- Fix conservative mesh-merge rejection on Android OpenGLES3 by distinguishing mesh inputs from values passed between shader stages. Validate complete pass interfaces and their preprocessor dependencies without shader-name exceptions or increasing keyword enumeration limits.
- Reuse verified interface coverage through the shader analysis cache while retaining conservative handling of actual index inputs, unsupported stages and incomplete shader sources.
- Enable `Allow Shader Index Changes` by default in the mobile template and Installer settings for Android and iOS. Keep the Common/PC default disabled.
- Add regression coverage for combined shader stages, conditional input declarations, minimum-precision input types, cache reuse and platform-specific Installer defaults.

## 0.0.30

- Fix optimizations being skipped when entering Play Mode without Avatars 3.0 Emulator. Recognize NDMF's internal activation and build-state helpers through the public `NDMFInternal` marker instead of treating them as unsupported runtime scripts.
- Preserve NDMF helper components until NDMF completes their lifecycle, while excluding their bookkeeping references from runtime dependency, transform and vertex-reader analysis. Keep conservative handling of unknown runtime scripts.
- Add regression coverage for active and inactive helpers, BlendShape baking, late SDK cleanup and repeated finalization. Verify equivalent optimization results through manual NDMF and SDK build paths.

## 0.0.29

- Add `Remove Unused Material Resources`, enabled by default. Remove texture references only after proving their sampling, loads, dimension queries, sampler states and derived inputs unused across all relevant shader passes and variants. Preserve fallback inputs, animated resources, unsupported producers and protected consumers.
- Share material ownership analysis between shader constant baking and resource cleanup. Rewrite eligible material copies and animation swap keys without changing source assets, texture scale/offset or Material Variant inheritance.
- Improve shader cache reuse by tracking actual compiler inputs instead of unrelated project settings, and cache completed possible-read inspections without caching compiler failures. Keep constant assumptions, source/include dependencies, keyword coverage and target settings in the validation contract.
- Reuse mesh merge planning and unaffected analysis snapshots after known mutations. Retain invalidation at external mutation boundaries and record shader cache miss causes for build diagnostics.
- Simplify proven effect-free nested state machines while preserving Write Defaults and externally addressed layers. Protect shared states and machines, as well as source layers with synchronized consumers that can override their motions or behaviours.
- Expand regression coverage for synchronized animation output, shared state ownership, material resource consumers and shader cache invalidation.

## 0.0.28

- Preserve material render queues when generating shaders for shared constants or VertexID preservation, preventing unintended changes to transparent and shadow draw order.
- Prepare synchronization and precision changes before external parameter layout recorders, including avatars already within budget or with multiplexing disabled. Keep desktop and mobile wire layouts consistent.
- Account for Expression parameter clamping and SDK integer representations when evaluating ordered Parameter Drivers. Preserve reachable states that depend on clamped writes, including zero-value additions after out-of-range copies.
- Retain Driver copies when replacing them with constant assignments would change storage behavior. Check every shared parameter declaration and avoid constant assumptions when unknown StateMachineBehaviours can write during initialization.
- Refresh constraint and static-frame proofs after destruction callbacks introduce new writers or readers. Handle externally destroyed targets and descendants without stale-reference errors, while retaining batched processing for ordinary static-frame removal.
- Expand regression coverage for nested StateMachines, shared animation roots, low-frame-rate execution, repeated mesh assembly and hierarchy relocation across integration callbacks.

## 0.0.27

- Fix build failures caused by stale references to removed VRCParentConstraints during consecutive constraint optimizations.
- Refresh dependency proofs and animation path mappings after hierarchy changes and deletion callbacks, including callbacks that decline a removal. Preserve animated descendants while continuing eligible constraint simplification.
- Add regression coverage for consecutive removals, newly introduced readers, externally destroyed candidates and animation path relocation in both NDMF and native controller processing.

## 0.0.26

- Recognize VRCStation dependencies and generated collider targets. Remove stations inside features proven permanently inactive while preserving live stations, occupant controllers and referenced transforms.
- Distinguish parameter value dependencies from feature activation conditions during automatic input freezing. Preserve required calculations without unintentionally keeping unrelated feature toggles adjustable.
- Keep generated parameter transport layers at zero pose weight so they cannot interfere with animation default restoration when another feature is disabled. Preserve Parameter Driver execution and transport timing.
- Fold Parameter Driver copies into constant assignments when lifetime invariants or verified state-entry paths prove the value at every read. Track local and remote execution separately, then remove unused buffer writes and declarations through the existing cleanup passes.
- Extend final SDK cleanup to proven inactive layers, unused duplicate parameter declarations with compatible defaults, and unused frozen local Expression parameters. Preserve state behaviour effects, network channels, retained sensors and late generator interfaces.
- Expand regression coverage for Station dependencies, low-frame-rate parameter transport, Driver control flow and native Float rounding. Update the numeric reference tests to match Float storage semantics.

## 0.0.25

- Add `Remove Unused PhysBones` (enabled by default), tracing weighted geometry, indirect transform consumers and parameter outputs before removing a simulation. The analysis repeats after other optimizations and late builders change its consumers.
- Add `Preserve Grabbable PhysBones` (disabled by default) to retain invisible grab targets when their effect on overlapping grab selection must be preserved.
- Treat SDK network-ID registration as metadata during unused PhysBone analysis. Remove registrations belonging only to deleted simulations without renumbering surviving IDs.

- Preserve mesh reduction selection, scope, quality and per-renderer minimum boundaries across AAO's automatic merging. Compatible meshes can still merge after reduction.
- Leave reducible geometry unchanged when fixed geometry and minimum triangle counts already exceed the budget, and explain the impossible budget in the build diagnostic.

## 0.0.24

- Show ALTO build failures in the NDMF Console with the cause, corrective guidance and relevant object links. Include errors and resource-budget warnings from ALTO's late SDK callbacks.
- Reserve triangle budget for additional material passes that mesh assembly can expand into explicit submeshes, and validate the actual count after assembly. Include non-reducible quad meshes in the budget.

## 0.0.23

- Preserve authored empty animation clips when curve pruning has nothing to remove. Avoid adding duration placeholders that change Humanoid pose release and controller gesture restoration; retain placeholders when the last real track is removed.
- Preserve recorded multiplexing wire formats when a mobile feature is frozen, removed or kept local with a different authored precision. Validate encoding compatibility only for active synchronized codec inputs; keep fallback transmission and omit inactive decoders.
- Apply audio exclusion to generated sources as well as authored sources, including late SDK output. Remove spatializers before their required AudioSources, preserve selected replacements and shared animation users, and reject retained-reference conflicts.
- Recheck PhysBone filtering, orphan colliders, renderer-type exclusions and additional material passes after external optimizers and SDK generators. Follow registered renderer replacements for source slot and BlendShape-region exclusions without replaying indices on relocated output layouts.
- Include state-machine behaviour references when deciding whether automatic renderer exclusion is safe.
- Apply captured renderer settings to late generated outputs and reuse their lighting anchor without overwriting previously baked animation defaults.
- Pack texture atlases once against final generated outputs, before triangle reduction and mesh assembly. Preserve atlas selection boundaries through optional external merges and execute only ALTO's TTT inputs in an independent texture-processing domain.

## 0.0.22

- Omit renderers proven unobservable by object dependency analysis from texture atlas inputs. Preserve toggleable, referenced and explicitly protected renderers, defer hierarchy deletion until generators finish, and revalidate omissions after later build passes.
- Treat known animated material and mesh assignments as dependencies of their owners instead of independent runtime outputs. Remove their animation curves only after every bound owner has actually been collected, preserving shared clips and unknown retargeting.
- Settle constant object and material outputs before occlusion and atlas preparation. Occlusion accepts proven invariant visibility and resource assignments while retaining variable, ambiguous and Contact-driven inputs.
- Allocate mesh reduction budgets after final geometry and dependency cleanup, including late SDK changes. Preserve renderer selection boundaries until reduction commits and avoid repeatedly simplifying an already-reduced result.
- Plan texture bakes per material consumer and defer eligible image generation until live atlas inputs are known. Preserve early generator readers and textures changed by generators.
- Settle logical outputs before planning parameter transport, then emit its controllers and declarations separately. Preserve authoring readers and recorded cross-platform wire layouts.
- Treat intermediate PhysBone counts as diagnostics and enforce budgets after final runtime cleanup.

## 0.0.21

- Fix shared shader constant baking for generated surface shaders by preserving Unity engine include resolution. Resolve imported shader aliases only against their verified native dependencies.
- Support comma-separated scalar uniform declarations and additional native pure operations, including paired sine/cosine results, wide integer multiplication, division and bit-field insertion. Keep unsupported declarations and control flow conservative.
- Reduce repeated shader include discovery and reuse vertex-ID adapter plans within validated source snapshots. Prepare adapters only when merge ordering or vertex compaction can require them, and reject incompatible renderer settings before material-animation analysis without weakening merge checks.

## 0.0.20

- Share constant-output analysis across material slots and properties, BlendShapes, transforms and supported component settings. Bake proven final outputs into build defaults while preserving Write Defaults history, partial blending, animation events, native writers and stateful initialization.
- Add ALTO Optimization Policy with per-feature numerical tolerance, permission to change initial visual values, and shader constant-folding permission. Keep parameter decisions, control flow, indices and invalid values exact.
- Remove geometry proven unable to render through every remaining animation, deformation and shader pass. Preserve external mesh readers, geometry-generating shaders, culling effects, skinning and shader index contracts.
- Add opt-in shared shader constant baking. Substitute values before compilation only when all uses agree, preserve dynamic inputs and ShaderLab render state, and support verified imported shader programs and UsePass dependencies. Keep mobile shader allowlists protected and leave shader replacement disabled in the default template.
- Extend persistent shader analysis caching across source preprocessing, imported programs and constant specialization, with a shared 100 GB disk budget. Validate source dependencies and compiler inputs before reuse without reducing variant coverage or proof limits.
- Reuse mesh merge planning, native shader discovery and serialized reference layouts. Invalidate only affected analysis facts after known rewrites, retain full invalidation at external mutation boundaries, and refresh Native Face Tracking output liveness when mesh contents change.
- Remove Inspector Analyze and preview actions that no longer represent the final build pipeline, together with their unused preview code.

## 0.0.19

- Reduce repeated shader inspection across optimization stages. Reuse immutable declaration, specialization and lexical facts, memoize long-source lookup hashes, and reuse Unity preprocessing only after checking source dependencies and live compiler settings. Keep material assumptions, variant coverage and logical analysis budgets separate.
- Reuse content-addressed shader declaration plans, specialized programs, preprocessor dependencies and input-use summaries across builds. Revalidate includes and constant inputs, retain full keyword coverage and logical compiler budgets, and use optional native SHA-256 for large inputs without changing digest values.
- Answer shader-input queries directly from the cached complete compiler reflection inventory. Remove redundant per-query disk records and repeated source hashing during input lookups.

## 0.0.18

- Extend material-animation interference checks with compiler-proven uniform usage after substituting immutable material constants. Keep every property the proposed merge can animate dynamic, retain ShaderLab render states and runtime keyword coverage, and preserve unknown inputs.
- Cache compiled shader-input facts independently of avatar builds. Key records by source, substituted constants, compiler settings and analysis revision; reuse them across input queries and editor restarts. Recover from missing or corrupt records without changing proof coverage or limits, and provide a cache-clear menu.

## 0.0.17

- Keep mobile control behavior settings in the Installer's Advanced mode. Simple mode explains which controls remain adjustable without requiring knowledge of parameter compression, and retains any custom Advanced settings.

## 0.0.16

- Reduce repeated object and Animator analysis within unchanged build snapshots, share immutable clip-output facts between local and remote contexts, and invalidate reused facts after rewrites or callbacks. Stop propagating value domains that already contain every representable input. Reuse proven irrelevant shader text only when its observed macro inputs and query are unchanged. Reduce shader-analysis allocations and run independent native compiler requests concurrently while preserving deterministic proof consumption and analysis limits.

- Merge independent renderer-wide material animations when shader analysis proves their outputs cannot interfere, including animated replacement materials. Relocate the original writer profiles, remove unobserved competing writers, and preserve native defaults, compound channels and Write Defaults behavior. Reuse the shader preprocessor for batched, platform-aware uniform absence proofs.

- Preserve shader VertexID values during final mesh assembly. Place an index-sensitive input first without changing the destination renderer, morph interface or draw order; keep inexpensive original layouts, and use verified original-ID vertex attributes when compaction saves more data. Generate literal offsets for small shader groups and share a uniform adapter at the configurable distinct-offset threshold. Retain unsupported shader contracts and preserve submesh base vertices during region filtering.
- Relocate compatible ParticleSystem triangle-surface readers to merged renderers while retaining their isolated material ranges. Preserve whole-mesh readers, animated shape settings and unverified coordinate changes.
- Classify native particle shape renderer references as geometry readers rather than Transform writers, and tolerate only reconstruction roundoff when comparing their fixed frames. Protect indirect UV aliases when selecting an original-ID attribute.
- Preserve particle emission distributions by default. Add opt-in Preserve Particle Random Sequence for deterministic replay, selecting the source root-bone frame independently of the pinned renderer. Retain uncertain or nonuniform relative scale and incompatible exact-frame requirements.
- Support animated material replacement during mesh merging. Validate every possible shader, isolate independently animated slots, relocate paths and slot indices, and remap keyed materials to VertexID adapters where needed. Preserve null keys and timing; retain unverified mesh swaps, bindings and changing first-material default interfaces.
- Narrow mesh shader-input analysis using stable material-local keywords and declared keyword alternatives. Preserve unknown runtime variants and bounded analysis, and distinguish keyword changes and generated shader replacements in cached proofs.
- Track ordered preprocessor state, macro expansion and include dependencies before native shader-input checks. Skip proven inactive inputs and irrelevant keyword choices, retain unresolved Unity/compiler behavior, and cache parsed includes within each build snapshot.
- Generalize shader-input queries to semantic families and indexed inputs. Follow input-use dependencies and compiler-proven independent calls, covering newly discovered variants to a fixed point instead of requiring unrelated shader code to match. Share unchanged macro state across branches and reuse native preprocessing within a build snapshot.
- Share input-use summaries and proofs across identical programs and compatible material constants. Respect named UsePass imports and the built-in renderer's LightMode schedule while retaining all-source property discovery and unknown pipelines.

## 0.0.15

- Preserve component traversal and competing Contact output order when flattening static containers, including partial relocation and rollback. Keep movable prefix/suffix branches optimized while retaining interleaved branches that cannot preserve order.
- Recognize indexed and macro-pasted shader input semantics in the source fast path. Keep Linear-project Gamma uniforms unknown when their exact uploads cannot be recovered, while retaining independent scalar and compiled-input proofs. Validate GPU uniform uploads and native SDK Contact outputs in regression tests.
- Use complete shader keyword metadata for built-in fallback passes whose runtime pass identifiers cannot be queried safely through Unity's per-pass API.
- Use relative uniform-scale checks for Contact/collider geometry and compatible PhysBone frames, preserving ordinary floating-point tolerance without collapsing strongly nonuniform small scales.
- Resolve destination name collisions during static grouping-object removal with deterministic suffixes and coordinated animation, mask and SDK behaviour-path relocation. Preserve ambiguous original paths and external naming interfaces. Support origin-preserving rotation and positive uniform scale above compatible PhysBone roots while retaining translated parents, Polar limits, unknown versions and animated settings.
- Allow local builds without a Blueprint ID or usable reference parameter layout. Keep current-platform compression and final transport validation, apply valid recorded layouts when available, and retain the confirmed-reference requirement for publishing. Local evaluation never updates upload records.
- Treat external humanoid scale writes conservatively. Add Assume Fixed Humanoid Bone Scale, disabled by default, to opt out of this unknown input in shared transform proofs while retaining position/rotation and all explicit scale writers.
- Add Fold Static Transforms Into Components, enabled by default. Fold compatible Contact receiver and collider geometry into local offsets and dimensions, retain observable Contact frames, and rebase compatible constraint sources without changing source slots or weights. Keep original frames for unsupported native semantics.
- Refine PhysBone writer/dependency tracing using fixed explicit exclusions, and permit static skin-bone substitution for ParticleSystem surface readers without changing vertex/index/weight buffers. Flatten translated containers above animated TRS children by relocating position curves while retaining their tangents and timing.
- Unify Int ranges and Float precision under Precision Overrides. Source rows configure each type independently; individual rows detect the parameter type, take precedence and support Keep Existing exceptions. Support minimum or exact Float bit widths and explicit signed/unsigned representation while retaining artist settings by default. Record effective overrides across platforms.
- Add explicit external/Avatar-Driven input assumptions. Default to external inputs with compression allowed; Keep selections have priorities in that mode and hard external-input protection in Avatar-Driven mode. Add opt-in range analysis for unsigned bit reduction and compare representation profiles before choosing a transport schedule.
- Make Policy-to-Compression sharing explicit with Use Preserve for Compression, enabled by default. The Installer stores feature selections in Policy Preserve; the Compression Inspector shows shared settings read-only with navigation. Add three Freeze modes, defaulting to ignoring Compression selections while retaining the Policy's own Preserve list. Export only the original selection so two-way configuration does not create feedback.
- Minimize multiplex payload cost at each candidate batch count by sharing wider slots with minimum-precision inputs and allocating narrower slots when needed. Preserve exact quantization and representation, warn about exact-width fragmentation, and report actual selected widths.
- Automatically replace multi-Bool integer codecs with native reduced-width Ints. Canonical native ranges need no codec layer; offset or restricted ranges use one remapped Int. Keep one Bool for two-value ranges and honor existing uploaded Bool contracts.

- Support extra material passes during mesh merging. Keep shared source ranges until emission, preserve repeated final-submesh draws without copying indices when possible, and expand only ranges that cannot retain their original draw order. Keep vertex, skinning and morph data shared.
- Add Allow Animated Material Default Changes to Mesh Optimization Policy and Advanced Meshes in the Installer. Require matching animation writers and retain checks on unanimated channels; report changed starting values. Default off for Common and on for Mobile in the template and Installer.

- Add Allow Shader Index Changes to Mesh Optimization Policy, off by default for Common and Mobile. The Installer keeps input-use checks enabled. Scope the manual permission to affected inputs and preserve it through rigid conversion and late optimization without relaxing animation, material-default, sorting or coordinate checks.
- Compare animated material outputs by native property defaults and shared Animator evaluation instead of requiring identical material objects. Allow different defaults only when full output coverage is proven; retain partial weights, missing output states, compound-channel differences and changing layer weights. Preserve original material slots and assets.
- Refine shader mesh-input proofs with pass/stage/API keyword metadata and compiled input read masks. On Windows/D3D, specialize proven immutable standalone scalar material uniforms in analysis-only programs. Keep bounded complete variant coverage, unsupported declarations/backends, dynamic material inputs and compiler failures conservative; cache compiled proofs without rewriting shader assets.
- Expose independent Common and Mobile mesh-combining choices in the Installer's Advanced Meshes tab, explaining changes to local shader effects and transparent overlap order. Add a disabled Common mesh policy to the template; enable coordinate-space and transparent-sorting changes in the Mobile policy. Keep platform coverage disjoint when both policies are installed.
- Add Allow Transparent Sorting Changes to Mesh Optimization Policy, disabled by default and available on any selected platform. Require permission for each transparent input while preserving independent activation, sorting settings, coordinate, shader-input and material-slot-order checks.
- Refine mesh shader-input checks with bounded Unity preprocessing when the source-wide proof cannot decide. Cover all keyword subsets, passes, stages, configured graphics APIs and tiers before proving absence; retain meshes on incomplete coverage and cache results within the source snapshot. Keep material-property analysis conservative and separate.
- Rebind static skin-bone entries independently of renderer merge eligibility. Preserve vertex data, bone weights, morphs and drawing coordinates while releasing both leaf and intermediate helper bones.
- Rebase static PhysBone collider roots with compensated geometry, retaining component activation, identity and collision-list multiplicity.
- Add Merge Static Objects and per-type Component Hoisting options to Trace And Optimize Objects. Relocate supported components, serialized references and animation paths before collecting unused hosts; preserve activation, masks, native component uniqueness, shared output ordering and unknown runtime dependencies.
- Replace repeated fixed pass sequences with a dependency worklist across physics, hierarchy, Animator outputs and mesh assembly, including the final SDK boundary. Recompute invalidated facts, batch independent relocations and record per-pass timings without rerunning generators, atlas packing or mesh reduction.
- Share shader-source proofs within each optimization boundary, reuse binding destinations within immutable analysis snapshots, cache component type requirements, and skip reference-free serialized payloads. Preserve nested managed/exposed references, ambiguous animation paths and fresh analysis after hierarchy or external-plugin changes.
- Bypass static grouping frames for independently movable child branches even when a sibling requires the original frame. Preserve sheared transforms, simulation frames, inherited masks and animation path ownership.

## 0.0.14

- Evaluate effective SDK PhysBone permissions consistently across object liveness, orphan collider cleanup, local collider sharing and simulation merging. Custom modes with no allowed interactions can now optimize like disabled permissions; unused custom fields no longer prevent otherwise compatible merging. Preserve animation, explicit consumers, collision multiplicity and unknown permission modes.
- Add regression coverage for animated collider permissions, PhysBone component reset tracks and separate Raycast origins, plus MA 1.19 integration checks for native global colliders, Reactive Blend Tree toggle output and preserved advanced parameter encoding/defaults.

## 0.0.13

- Preserve current-platform defaults, persistence and interpolation settings when a later parameter aligner replaces ALTO-owned padding with a known local input from the reference platform. Require matching slot provenance and wire encoding, retain consumer checks, and leave confirmed upload records unchanged.

## 0.0.12

- Ignore removed and EditorOnly occlusion targets and occluders both when capturing build settings and before evaluation. Keep explicit selection modes and reject invalid live references, so third-party pass ordering cannot turn an otherwise valid build into a missing-target error.
- Prepare SDK parameter compression and mobile layout alignment after ordinary generator validation, while retaining precedence over late budget-based compressors. This keeps RealWet's original synchronized Bool contract visible during its early checks. Preserve direct NDMF bake behavior, generated asset persistence, transport validation and upload-only layout recording.

## 0.0.11

- Extend compatible skinned mesh merging with per-state visibility analysis. Recognize equivalent constant-leaf toggle trees across separate clips, including nested 1D/2D trees and unnormalized Direct composition with Write Defaults On. Preserve initial values, ancestor gates, masks, missing-track history and independent layer/controller contexts; keep unsupported evaluation on the existing exact-writer proof.
- Cache visibility projections within each animation-index snapshot and report groups that use the stronger proof. Validate native Unity outputs through state transitions, partial layer/playable weights and changing toggle inputs.

## 0.0.10

- Allow Before Generators material conversion to share inputs with Particle, Line and Trail Renderers selected for removal by Rendering Filter. Keep isolated copies on their original shaders until generators and filtering finish, then verify that no retained renderer, generated material copy or live animation still uses them. Preserve scope, platform, explicit preservation and component-dependency safeguards.

## 0.0.9

- Support VRChat SDK 3.10.6 Native Face Tracking in BlendShape protection, Animator reachability, parameter specialization and output liveness. Follow blend-set controls through other sets and forwarded Animator values, and remove dead controls, parameters and menus when their outputs disappear.
- Merge compatible Native Face Tracking meshes while retaining shared morph names, matching Animator writers and interpolation frames. Preserve independent defaults and incompatible extrapolation ranges. Correct multi-frame sampling above the last frame to match Unity's native deformation.
- Track advanced Contact parameter outputs and Material Contact shader consumers. Keep shader readers and animated material swaps in the dependency graph, remap renderer targets during compatible merges, and collect contacts whose outputs become unused.
- Support parameter-only Raycast 1.1 components and include constraint smoothing in parenting equivalence checks. Distinguish Native FT/Contact renderer references from Transform writers.
- Preserve SDK parameter bit widths, signed representation and custom interpolation when copying or aligning layouts. Record the full wire encoding, group multiplex payloads by encoding, and retain custom temporal interpolation on native inputs. Use native reduced-width signed/unsigned integers for compatible explicit ranges without generating Animator codecs.
- Consolidate compatible unreachable Animator states into a single binding-only clip per layer at the final runtime boundary. Preserve Write Defaults coverage, live states and transitions; keep shared states and unsupported motion metadata intact. Controlled by Remove Unreachable States.
- Simplify 1D Blend Trees whose branches reference the same constant clip under Simplify Constant Blend Trees, preserving zero-valued writes, binding coverage and timing safeguards. Keep Direct weighting, changed child sampling and ambiguous thresholds intact.
- Remove output-free nested Blend Trees beneath unnormalized Direct trees after their animated targets disappear. Separate constant-pose analysis from motion timing so clips with nonzero duration can be simplified when no transition, synchronized layer, behaviour or animated sibling observes that timing. Preserve normalized blending, masks, additive layers and Write Defaults Off contexts.
- Remove missing-target animation bindings at the final runtime boundary, retaining clip duration and SDK proxy/humanoid clips. Feed removals back into dependency analysis without repeatedly rewriting duration placeholders.
- Show an explicit Enable Platform Filter checkbox in the optimization platform filter Inspector, including its disabled status when Unity omits the component header checkbox.
- Require VRChat Avatars SDK 3.10.6. Add editor fixtures using actual SDK components, native mesh deformation and complete output-finalization passes.

## 0.0.8

- Enable Remove Ineffective BlendShapes by default. Remove empty separator shapes and morphs affecting only removed geometry, including animated shapes, by checking exact position, normal and tangent deltas across all frames and remaining submesh indices. Preserve explicitly protected shapes, Descriptor/MMD channels and renderer-reader dependencies.
- Remove empty generated zero-reset groups and their animation bindings. Feed the resulting lack of outputs into downstream Animator, parameter and menu analysis while retaining observable state behaviours and transition timing.
- Preserve zero-duration clips when their last real binding is removed, and remove output-free static Direct Blend Tree branches when state-logic analysis proves them unobservable. Keep normalized, additive, masked and default-sensitive cases conservative.

## 0.0.7

- Fix time-multiplexed parameters failing to update remote avatars at low frame rates. Replace short exit-time frame steps, use full normalized timer cycles, and receive each batch on its first observed publication before committing the complete snapshot.
- In Guarded mode, invalidate old publication tags before reusing shared payload slots, and retain publications for at least 0.2 seconds. Cover 5–90 FPS, independently scheduled peers and 10 Hz packets, delayed fields, missed batches and interrupted snapshots with native Unity regressions.
- Add a Low Latency transmission mode with direct packet sampling and periodic longer sweeps for slow observers. Default the Installer template to Low Latency with a 0.1-second hold; connected instances inherit this unless overridden. Retain Guarded for directly added components, expose the coherent-packet assumption, and reuse the reference upload's recorded protocol on other platforms.
- After a receive timeout, require a different publication before restarting reception. Prevent a retained old tag from reviving a partial snapshot during an outage longer than the epoch wrap interval.
- When changing transmission modes, upload the reference platform first, then rebuild and upload other platforms using the new recorded protocol. Existing template instances without overrides now select Low Latency.

## 0.0.6

- Report unreadable Material Atlas input meshes before accessing their UV data. Include the mesh name, the original model asset path when available, and instructions to enable Read/Write, instead of reporting a misleading missing UV0 channel.

## 0.0.5

- Install a connected instance of the bundled default settings prefab. Record avatar references, selected values and optional removals as instance overrides, preserving the link through Undo/Redo and nested avatar-prefab saves without changing the package asset.
- Default the Installer to a Simple workflow with explicit AFK, feature, PhysBone and mesh choices. Keep the full UI in Advanced mode without resetting choices. Add a searchable PhysBone checklist with Hide Inactive PhysBones enabled by default; hidden entries retain their selections and no physics priorities are chosen automatically.
- Initialize mobile component exclusions for recognized Light Limit Changer, marshmallow PB, Pudding and RealSweat authoring types without package dependencies or object-name matching. Keep all suggestions editable.
- Add mesh-region presets and a Shinano original-face overlay preset containing only region names and geometry fingerprints. Ignore skinning, added BlendShapes, reordered vertices and duplicate positions. Apply unique exact matches initially; require selection for approximate distribution matches or ambiguous presets, without storing source geometry or asset references.
- Evaluate AFK animation candidates and initialize full-detail face mesh selections when assigning the Installer's avatar. Keep manual list edits, retain an AFK refresh action for later animation changes, and remove the redundant face-mesh button.
- Suggest a body mesh for occlusion removal from generic naming, material and BlendShape evidence when assigning an avatar. Select all of its BlendShapes initially, leave ambiguous cases for manual selection, and exclude nested avatars and EditorOnly meshes from discovery.
- Describe Installer choices by their effects and group controls in Common, Mobile and Cross-platform frames with explicit platform labels. Offer Optimize Mobile Only and use a fixed 256-bit synchronization target in the installer.
- Add an avatar setup installer and reusable settings template. Configure Common/mobile optimization, parameter preservation, feature filters, geometry and atlasing, then install one undoable hierarchy scoped to the avatar root. Validate references and optional dependencies; reject duplicate installations without overwriting existing settings.
- Discover AFK BlendShape clips from the built-in parameter across descriptor and component controllers, including transition paths, overrides and supported Blend Trees. Review shared clips separately and recheck candidates before installation. Default body-region candidates to all BlendShapes.
- Add ALTO Optimization Platform Filter for settings subtrees, without removing objects or affecting other packages. Keep cross-platform synchronization outside the installer's mobile-only Common group.
- Include a generic Mobile Toon Standard reference material with white tint and culling disabled for material atlases.
- Add ALTO Mesh Optimization Policy with one scope and platform selection for coordinate-space changes, rigid mesh conversion and material-slot reordering. Keep Trace And Optimize Meshes conservative by default. Remove its former per-option policy fields; configure the new component explicitly when upgrading.
- Preserve per-input mesh permissions through optional external renderer mapping, internal merges and late SDK optimization. Narrower scopes can disable broader permissions; conflicting policies at the same scope and platform are rejected.
- Split new filter setups into ALTO Build Exclusions for authoring objects, components and audio, and ALTO Rendering Filter for generated rendering output, material slots and BlendShape regions. Each component has an independent scope and platform selection. Existing combined Build Filter components remain supported.
- Preserve rendering rules across early exclusions without treating deliberately removed targets as missing generated output. Document platform-first settings hierarchies and shared Android/iOS policy selection.

## 0.0.4

- Persist all generated Animator dependencies after late SDK commits, including cloned Parameter Drivers and Tracking Controls. This fixes behaviours that worked in memory but were missing from saved build assets, affecting facial tracking and other state-driven features.
- Preserve higher-dimensional UV aliases and distinguish absent UV attributes from implicit component defaults when merging meshes. Keep original shader inputs for mixed 2D, 3D and 4D layouts.
- Retain unsupported zero-speed lilToon texture-sheet frame selections during baking. Independent static tone correction can still bake without changing the selected frame.
- Preserve explicitly mapped secondary textures, masks and UV transforms during early material conversion. Use a bake's generated texture only for its declared replacement property.
- Include animated material swaps when checking a texture bake's scope. Retain original baking inputs when consumers are outside the scope or cannot be resolved safely.
- Add serialized Animator reload regressions, native rendering comparisons, and deterministic fuzz coverage for state reachability, UV layouts, parameter upload records and triangle-budget allocation.

- Add opt-in lilToon main-texture baking to Trace And Optimize Materials on PC and mobile. Use lilToon's public baker on build copies, preserve animated/unsupported composition, and bake selected inputs before early atlas shader conversion.
- Allow Build Filter to remove a feature referenced only by a parameter Freeze source. Skip the removed source's rules without applying them to another namespace; preservation and runtime dependency conflicts still stop the build.
- Disable Meshia Smart Link for skinned and morph-bearing reduction inputs. Prevent overlapping undeformed geometry with different skinning from being connected across the avatar, including merged pairs of earrings.
- Preserve an all-Write-Defaults-On controller when generating integer compression and time-multiplexing layers. This prevents unrelated expressions from sticking after playback and avoids changing Direct Blend Tree facial outputs; WD-Off and mixed controllers retain their existing mode.
- Model the SDK's hidden PhysBone parent-change listener as a dependency of its PhysBone instead of an unknown global runtime reader. Keep live listeners and collect orphans without blocking Android atlasing.
- Accept value-preserving Bool/Int/Float conversions of private parameter constants by late build optimizers, while continuing to reject changed values, writers, unsupported types and public contract changes.
- Merge skinned renderers with equivalent animated `updateWhenOffscreen` signals. Treat proven default-valued outputs as static; changing signals still require matching writers, masks and expanded bounds. Ignore dummy renderer bindings only when neither serialization nor Unity's native animation lookup finds the property.
- Evaluate initial visibility from reachable motion outputs even when unreachable clips remain for Write Defaults binding coverage. This allows filtered PhysBone inputs to eliminate their inactive Grab meshes without manual value overrides.
- Collect permanently disabled global PhysBone colliders when no live animation or remaining consumer needs them. Preserve dynamic, explicitly protected and referenced colliders.

## 0.0.3

- Publish the expanded optimizer as ALTO. VPM replaces the previous Advanced Avatar Optimizer and Trace And Optimize BlendShapes packages to prevent duplicate scripts.

- Add explicit Preserve, Replace Fully Covered and Chain policies for existing TexTransTool atlases. Protect shared consumers before early conversion, require complete coverage before takeover, and repack completed UV0 atlas outputs without invoking private TTT build APIs. Preserve skinning, vertex attributes and all BlendShape frames when splitting shared vertices.
- Capture build error stacks and add Build Failure Diagnostics to Build Filter and the Tools menu. Identify participating build-only component types from stack signatures, show ambiguous instances, test individual exclusions on fresh build copies, and add only user-selected candidates to the source filter with Undo. Preprocessing success is not a guarantee of equivalent behavior or successful upload validation.

- Default new compression components to Automatic By Priority: try persistent menus, internal computations, runtime-driven values and inferred external inputs in that order. Follow external input dependencies without artist-specific names, trim the first feasible tier, protect momentary paths and explicit preservation, and report decisions and any external-input multiplexing. Existing explicit selection modes and recorded cross-platform contracts remain intact.
- Honor visible cross-platform Parameter Policy preservation while choosing the automatic reference contract. Keep platform-specific freezing disabled on other platforms and reject preservation conflicts with already recorded contracts.
- Restore a known local input if a late layout tool re-enables synchronization at its original reference padding slot. Require exact slot provenance, type, default and Saved metadata; retain the local declaration and consumers while restoring the anonymous wire. Unknown aliases and changed logical declarations still fail validation.
- Remove proven empty Write Defaults On override layers after SDK generation. Preserve additive/WD-Off pose effects, masks, synchronization targets and same- or cross-playable layer controls. Count completed removals for stable dependency convergence.
- Reconsider mesh merging at the final SDK boundary after late authoring readers disappear. Reuse scope, preservation, shader and visibility checks, current native animation paths, and dependency convergence.
- Accept externally renamed anonymous padding only when it replaces this build's own unused padding at the same wire position and type. Prepare non-reference layouts even when already within budget; retain strict checks for real transport changes.
- Add explicit audio-source exclusion before generators, preserving selected sources and retained listener effects. Remove unneeded filters and SDK spatializers before their required sources and validate remaining readers before mutation.
- Wait for delayed Editor initialization before build analysis. Reject premature synchronous analysis and atlas setup before optional backends can fail with uninitialized compute resources.

- Prove implicit Write Defaults independently of ordinary Direct/1D tree weights. Remove dead dynamic calculation chains and replace effect-free trees with an existing leaf while retaining layer indices, mixed/default-sensitive states, preserved parameter values, events and SDK behaviour effects. Shared empty clips no longer make input preservation retain unrelated effect-free state logic.
- Add independent unused Animator parameter declaration cleanup at the final SDK boundary. Keep public synchronization/layout contracts, menus, sensors, platform/external inputs and names used by any controller; leave declarations available to late generators during earlier NDMF passes.

- Add ALTO Contact Filter, defaulting to Android and Keep Listed. Filter Senders and Receivers after generation and late SDK processing, track explicit selections through replacement/reparenting, validate preserved inputs and references, and remove exclusively orphaned animation bindings without changing shared clips or timing.
- Trace Head Chop through its controlled bones instead of treating it as an unconditional output. Collect unused Head Chop components and their orphan target hierarchies while retaining live skin/child outputs, external targets, animated references and explicit preservation.

- Rename the package to ALTO (Avatar Link-Time Optimizer), using static analysis to optimize VRChat avatars. Rename all Advanced component prefixes to ALTO, preserve script GUIDs, and update package IDs, assembly names and editor integration.

- Count only completed object and constraint removals during dependency convergence. If an editor integration declines deletion, retain the surviving target's bindings and parenting, recheck required components, and stop retrying an unchanged graph.

- Separate dynamic parameter preservation from object liveness. Collect proven unobserved transform/constraint chains and orphan components even when their mutable clips also depend on preserved inputs. Retain the inputs, live outputs, timing, expression metadata and explicit object/component preservation.

- Evaluate continuous scalar outputs of fixed 1D Blend Trees, including single-writer Direct wrappers. Remove redundant position/scale and component-float curves when their interpolated output equals the existing value; retain quaternion, discrete, dynamic, ambiguous and non-finite cases without changing initialization poses or clip timing.

- Prove zero-weight constraint sources independently of other animated sources. Compact their weight and parent-offset bindings together, retain animation duration, and preserve shared bindings, unsupported source layouts and dynamic lock/freeze behavior.
- Preserve multi-source SDK weight normalization when compaction would leave one fractional or animated source. Use a zero-weight alias to the surviving source instead of retaining an unused hierarchy.

- Recheck final runtime object and Animator dependencies after SDK generators independently of Expression cleanup settings. Stop treating completed editor-only metadata as runtime output, while retaining explicit preservation, scope boundaries, late consumers and indirect references. Respect required-component removal order and preserve cumulative Expression reports across convergence.
- Avoid repeating converged Expression cleanup unless subsequent object or Animator edits invalidate it. Count menu and local-declaration removals as dependency changes, and retain iterative cleanup of cascading sensors and their controllers.
- Include late SDK-generated local readers in sensor dependency history before final cleanup. Their sensors can be collected when those readers disappear; external-only sensors still require explicit input freezing.
- Track controller ownership when recording sensor readers. A same-named private child Animator input no longer supplies evidence for removing an external-only avatar sensor, in either NDMF or final SDK cleanup.

- Trace audio filters and SDK spatializers through their actual audio outputs. Collect orphan effects and unused placement constraints after source removal, while retaining source/listener filter chains, component ordering and observed or preserved effects.

- Resolve empty SDK constraint targets as self-targets in object dependency collection. Remove unobserved constraint subtrees while retaining driven skin bones, external targets and preserved references, including Unity missing-object wrappers.

- Collect controller-less child Animator subtrees when no runtime output observes them. Retain root Animators, generated controller owners, bound Playables, live descendant animation boundaries and indirect or preserved references.

- Add explicit All Synchronized Inputs selection for time multiplexing, including non-menu and continuous inputs, while retaining Keep Native, policy and built-in protection. Retain strict Automatic Menu Inputs as a separate selection mode; report the snapshot delay and possible loss of brief changes.
- Track automatic compression writer influence per verified owner/remote context instead of combining private temporary writers across instances. Retain conservative fallbacks for uncertain controller ownership.
- Support existing Bool, Int and Float IsLocal declarations in both transport codecs. Validate unsupported identity types before changing controllers.

- Reapply resolved parameter constants after late SDK controller generation, independently of expression cleanup. Validate current paths, preserved dependencies, scope and private constants before committing; retain the original logical selection, defaults and network declarations.

- Report automatic multiplexing exclusions per input and their bit costs. Publish selection diagnostics even when budget validation fails, so preservation, dynamic dependencies and unsupported menu inputs can be distinguished without weakening the policy.

- Add ALTO Parameter Compression: explicitly encode bounded Int inputs as N Bool slots, retain local OSC names and Saved values, and record the encoding in ALTO Parameter Layout for other platforms. Add final dependency-based unused synchronization removal and native-representation preservation. The integer codec clamps remote out-of-range values and does not promise atomic multi-bit updates.

- Add optional automatic or explicitly selected time multiplexing on reference platforms including PC. Plan typed payload slots against a configurable network budget, buffer full cycles, recover from missing batches and expire partial snapshots. Keep protected inputs native and preserve logical local names, Saved values and native Float payload quantization. Record the protocol for other platforms and prepare over-budget transport before late SDK processors; reject external protocol rewrites. This trades response time and Animator work for network bits and is not reliable delivery of brief events.

- Apply automatic parameter freezing consistently to computed Expression Parameters. Protect the resolved Preserve dependencies and VRChat built-ins without treating Driver/curve-written outputs as a separate implicit preservation category. Keep internal-only calculations outside automatic input selection.

- Trace ordered Parameter Driver reads and overwrites. Remove unobserved internal writes replaced by a valid Set before use, while preserving intermediate network, sensor, external and explicit Preserve values. Keep dependencies feeding Random with Prevent Repeats, including when only its shared random side effect remains observable.
- Resolve value dependencies at each read within a Parameter Driver, so later writes do not create false dependencies for an earlier constant-derived output. Share the analysis with parameter policy and menu cleanup, preserve all externally observed writes, and retain the original dependency graph when SDK operations cannot be verified.
- Separate verified owner and remote-instance dependencies using IsLocal and local-only Drivers. Follow synchronized values from owner to remote consumers without connecting private temporary values across instances. Carry the same execution context into parameter-curve, Driver and menu cleanup, and retain explicit preservation roots separately from their derived dependencies. Fall back when instance identity or child Animator ownership is uncertain.
- Carry NDMF controller ownership through parameter policy, binding safety, expression cleanup and compression analysis. Analyze independent child controllers with variable inputs and retain all possible executions for shared controllers and behaviours. Report why identity contexts cannot be established when requested by diagnostics.
- Accept avatar-owned IsLocal declarations using Bool, Int or Float according to VRChat's documented runtime conversion. Verify typed transition and output equivalence, while retaining missing declarations, Trigger types, identity writers and runtime controller replacements.

- Share a unit-weight Write Defaults proof across unused state, parameter and menu analysis. Collapse output-free state machines containing proven constant Blend Trees while retaining their original default motion, layer index and implicit defaults; preserve unknown, varying, negative and ambiguous weight configurations.

- Treat missing SDK constraint targets as self-targets using Unity object-null semantics. Preserve the driven skin bone when the optional target contains an empty or destroyed Unity reference, including constraints on generated avatar hierarchies.

- Share constant 1D Blend Tree branch selection between Animator simplification and invariant-output analysis. Ignore proven zero-influence motions while retaining clip timing, dynamic inputs, ambiguous thresholds and non-neutral outputs that differ from the authored pose.

- Record nested optimization timings and Editor memory samples in build analysis, including failed stages and SDK finalizers. Preserve parent/child relationships to prevent double counting and document the limits of endpoint memory sampling.

- Distinguish scale mutation from possible winding reversal when merging coordinate roots. Proven nonnegative Head Chop settings can share a mesh when the whole input follows the affected frame, while retaining dynamic skinning, negative/unknown factors and independently controlled geometry.

- Prune constant zero-weight SDK constraint sources after proving their component settings invariant. Remove obsolete source-index curves safely and let dependency cleanup collect unobserved source hierarchies.

- Simplify constant Parent Constraints by preserving unchanged At Rest poses or replacing equivalent full following with hierarchy parenting. Preserve child animation paths, activation, scaling semantics, competing writers, references and explicit scopes.

- Track native constraint outputs separately from their source references. Add optional redundant local scale constraint removal to ALTO Trace And Optimize Objects, preserving authored scales and dynamic, referenced, out-of-scope or explicitly protected outputs.

- Accept early-converted material inputs transferred to generated renderers. Validate their provenance across selected geometry outputs, while still rejecting discarded or out-of-selection inputs and reporting the full source renderer path.

- Clarify Inspector selection lists and per-item overrides. Label automatic occluder and parameter overrides explicitly, hide inactive atlas selections and dependent settings, and keep mesh policies visible when they still affect other optimization operations. Changing display modes retains saved values.

- Resolve mutual retention between unused sensors and local Expression Parameter declarations at the final cleanup boundary. Recheck late SDK consumers and result transforms, retain synchronized/compressed transport contracts, and converge selected object/Animator cleanup without rerunning generators or mesh processing.

- Detach the depth render target before GPU occlusion sampling and select its color aspect explicitly. Reading an active target during build preprocessing could return zero and incorrectly delete exposed regions.

- Add ALTO Parameter Layout with reference-platform upload records, independent cross-platform padding and explicit handling of additional inputs. Use only NDMF and public VRChat SDK APIs; failed uploads and analysis never replace confirmed records. Invalidate stale records when the reference platform is successfully uploaded without a new layout. Reject late synchronized-declaration rewrites instead of depending on an external compressor's protocol.
- Add centralized BlendShape Exclusions to ALTO Build Filter, with searchable morph selection, multi-frame region unions, source-mesh isolation and validation of missing targets, scope and animated mesh swaps. Share mask extraction and selection UI with occlusion filtering.

- Preserve singular skinning inputs across AAO's automatic bone merging through public dependency declarations, then perform static-bone substitution without inverting collapsed transforms. Keep AAO settings and authored bone-merge instructions unchanged.

- Remove proven unused shader-property tracks even when their clips depend on preserved parameters. Keep those inputs, live material and morph outputs, source assets, clip durations and event safeguards intact.

- Prove invariant visibility across full-weight FX override layers and known immediate startup or Any State transitions. Handle root Exit/Entry selection without deleting states or callbacks, and preserve missing-track, delayed-transition, mask and layer-weight behavior. Share SDK layer-weight analysis with the initial-visibility policy.

- Avoid treating SDK Contact, PhysBone collider and Descriptor frame references as independent scale writers during mesh grouping. Keep referenced transforms and actual animation, physics or unknown-script writers protected.

- Fold inactive property tracks under proven zero-weight Direct Blend Tree inputs while preserving initial values, unrelated outputs and clip timing. Share native visibility-writer safeguards between object optimization and the initial-visibility policy.
- Collect permanently inactive renderers referenced by mutable clips driven by preserved parameters. Keep dynamic visible outputs, target Transforms, immutable clips and runtime references intact.

- Add an explicit Bake Initial Visibility option to Animator Parameter Policy. Initialize proven constant FX Active/Enabled outputs before occlusion and dependency cleanup, while protecting dynamic outputs, native visibility writers, scope boundaries and preserved parameters. The lossless object optimizer continues to preserve the original initial state.

- Add material-slot reordering to ALTO Trace And Optimize Meshes, enabled for Android by default, with platform selection and first-material preservation. Combine nonadjacent equal slots while retaining animated slots, reference boundaries and unsupported inputs.
- Recognize equal material-animation defaults when only adjacent repetitions of the same material differ.

- Add ALTO Mesh Renderer Settings Override with independently selected anchor, light/reflection probe and shadow settings. Support multiple scoped platform policies; reject conflicting assignments before writing renderer properties. Automatic and Explicit anchor selection are distinct modes, and explicit missing references fail validation.
- Make atlas group material selection explicit: All Unassigned Materials or Selected Materials. Empty selected lists select nothing. Parameter Freeze Mode remains explicit, with empty-list behavior explained in the Inspector.
- Recognize equivalent fixed lighting-anchor positions and unused probe anchors during mesh grouping without relaxing probe modes or shadow settings.
- Distinguish immutable clips from preserved parameter inputs when merging meshes. Retarget equivalent morph and renderer outputs while retaining independent controls and immutable animation paths.
- Allow missing morph tracks on fixed meshes to participate in merging. Remove ineffective source tracks without shortening clips, reserve missing destination names, and retain mesh swaps or external readers that could change the result.
- Exclude masks from controllers with no relevant binding types during mesh grouping. Retain all masks within a renderer-writing controller and independently check object-activation masks.

- Add ALTO Remove Occluded Mesh: searchable BlendShape region selection, explicit/automatic scoped occluders, conservative GPU coverage and visibility sampling, silhouette margins and multiple pose clips. Preserve uncertain regions and source assets.
- Add a current-setup removal preview and an isolated build-analysis entry point. Separate sampled geometry assumptions from runtime guarantees, honor animation/LOD visibility and shader-state uncertainty, and remove regions before morph freezing and reduction. When material conversion is requested, inspect its actual output before freezing region morphs.

- Add ALTO Trace And Optimize PhysBones with exact local collider sharing, external-writer analysis for Is Animated, unreferenced endpoint replacement and per-component preservation. Collision multiplicity, animation, external readers, scope boundaries and optional AAO mapping remain protected.
- Merge independent PhysBone simulations with identical constant settings and identity sibling roots, retaining original bone objects and skinning. Keep interaction/output parameters, curves, animated chains, unsupported roots and external readers separate; partition groups within 128 real transforms.

- Add ALTO Trace And Optimize Materials: remove provably unused saved data from generated copies, share exactly equivalent materials, and remap safe swap clips while preserving scope boundaries, variants, external references and source assets.
- Preserve VRChat Safety Fallback inputs in material-output analysis as well as saved-property cleanup; query the fallback shader declarations rather than infer material roles from artist shader names.
- Add ALTO Trace And Optimize Meshes after reduction: compatible skinned renderer groups, adjacent material-slot coalescing, morph animation remapping and Descriptor/MMD destination preservation. Keep skinning influences, collapsed bones, stored culling bounds and source assets intact; report incompatible inputs.
- Group meshes by runtime compatibility, with union bounds and an optional platform-specific coordinate-space relaxation. Preserve independent toggles, correct mirrored winding and tangent handedness, and retain independently animated scale-sign boundaries.
- Remove unreferenced vertices and unused or duplicate bone-palette entries with the same shader, reference and animation safeguards. Preserve full skinning influences, morph frames and retained vertex attributes.
- Rebind static skin bones through a shared runtime transform-writer analysis, without reparenting objects or inverting collapsed transforms. Re-run object and Animator cleanup after mesh changes, then clean expressions against surviving consumers.
- Add shared animation binding and runtime dependency graphs, plus optional unused object/component collection independent of AAO. Preserve skin bones, constraints, global colliders, immutable/shared animation targets and explicit scopes.
- Iterate final object and Animator dependency cleanup until no graph or hierarchy data is removed. Recheck previously observed sensor inputs after their consumers disappear, including after external marker removal; preserve network, menu, external and explicitly protected inputs. Report convergence without repeating generators or mesh processing.
- Trace Raycast result consumers and parameter outputs independently during object collection. Remove unused producers without dropping observable skinning, constraint, contact, external or animated result targets.
- Default new PhysBone Filter components to Keep Listed, preserving existing serialized modes.

- Show explicit All Renderers in Scope / Selected Renderers modes in Material Atlas and Mesh Reduction. Display the effective scope and build-generated renderer rule; an empty manual selection selects nothing, and preserved/unselected geometry still counts toward reduction budgets.
- Add Simplify Unused State Logic: trace condition/timing dependencies from observable outputs, remove dead internal calculations and collapse safe empty state machines while retaining default states, layer indices, implicit Write Defaults and random side effects.
- Add Remove Unused Transform Outputs to the object optimizer. Follow renderers, skinning, physics, contacts and serialized references through parent transforms and Unity/VRC constraint chains; remove unobserved constraints and animation writes without changing source assets.
- Add Remove Unused Material Properties to ALTO Trace And Optimize Animator. Prove absence across shader sources, generated passes, includes, macros, fallback shaders and material swaps; retain uncertain or preserved outputs and complete live Color/Vector properties.
- Reanalyze calculations after atlas conversion before AAO cleanup and after final merging. Remove unused internal Set/Add/Copy Driver operations while preserving network/external destinations and random side effects. Keep clip duration and source assets intact, and report removed outputs and analysis cost.
- Add ALTO Trace And Optimize Expressions with independent frozen/dead control, empty submenu and unused local parameter cleanup options.
- Trace menu inputs backward from observable outputs, including Parameter Drivers, normalized tree weights and SDK side effects. Preserve shared Parameter Policy dependencies, synchronized declarations, unknown shader consumers and explicit menu/control selections.
- Handle shared and cyclic menu graphs using build-owned copies, and report removed controls, local parameters and conservative fallbacks.
- Defer SDK expression cleanup until after late parameter compression, recheck final controller consumers, and retain original synchronized and newly generated protocol declarations. Account for implicit Write Defaults outputs.
- Add ALTO Animator Parameter Policy with platform selection, source references, per-source exclusions and transitive parameter preservation.
- Extract shared Animator parameter-dependency analysis, including transition inputs of computed parameters.
- Resolve supported generator parameter renames through NDMF and report unverified sources conservatively.
- Add single-avatar SDK preprocessing analysis with JSON resource and policy reports.
- Add ALTO Build Filter for explicit object/component exclusions and material-pass or submesh removal, with reference checks and animation-slot remapping.
- Default behavior-changing policies to Android and keep platform selectors out of equivalent-result optimizers.
- Respect MA Platform Filter on settings objects and ancestors, including early exclusions with Apply On Platforms set to All.
- Add ALTO PhysBone Filter with generated-component selection, shared/global collider protection, nested-chain boundary preservation and SDK resource budgets.
- Add explicit parameter freezing with source-name remapping, internal constant consumers, Driver/AAP writer removal, scope and Preserve conflict checks, and post-optimizer validation. Retain network slots and menu controls for later cleanup stages.
- Add build-default freezing and All External Inputs Except Preserved, retaining internal-only calculations and explicit Preserve dependencies. Support compatible constants shared across differently typed controllers.
- Add ALTO Trace And Optimize Objects to prune unobserved sensor declarations and redundant initial-value visibility/transform curves before AAO component collection and bone merging.
- Add object/component preservation through AAO's dependency API. Retain external-only sensor outputs, network/menu consumers, runtime transform writers and unsupported playback.
- Include VRCRaycast outputs and AAO Asset Description external parameter access in shared analysis.
- Add ALTO Material Atlas with Reference Material groups, explicit texture mappings, resolution priorities and optional TexTransTool 1.0.2 integration.
- Separate early reference-material conversion from final texture packing. Convert existing renderer inputs and dependent material-swap assets before generators discard incompatible shaders, preserve source identity through generated copies, and validate final animation and texture inputs. Provide explicit Before Generators / After Generators timing; source materials and controllers remain unchanged.
- Sample texture tiling and offsets into build-owned atlas inputs, isolate shared materials outside the selected scope, and preserve AAO removal-mask UVs through its public API.
- Preserve compatible numeric shader animations during atlas conversion, including complete Color/Vector channel bindings. Report texture-coordinate animation, lost protected outputs and unsupported input formats.
- Ignore the unused serialized Y parameter of Simple1D Blend Trees in dependency analysis. Proven constant inputs do not spread dynamic-output protection to unrelated material conversions.
- Isolate unsaved Animator graphs during build analysis using native graph constructors and serialized reference remapping.
- Add ALTO Mesh Reduction with optional Meshia 3.2/3.x integration, scope-wide triangle budgets, editable Descriptor-based preservation, priorities, minima and border preservation.
- Budget surviving geometry after AAO cleanup and follow renderer replacements through its public mapping API. Conservatively retain merged protected or out-of-scope inputs and report actual counts when a target cannot be reached.
- Preserve skinning and BlendShape layouts during reduction, retain unsupported mesh inputs, and reject overlapping Meshia reduction policies.

## 0.0.2

- Preserve Color and Vector animation channels during material constant baking. Removing individual channels could zero brightness, gamma, or alpha in Unity's material property blocks, producing black or invisible clothing.
- Add regression tests that compare evaluated Animator material output before and after optimization.

## 0.0.1

- Introduce Advanced Avatar Optimizer with independent Advanced Trace And Optimize Animator and Advanced Trace And Optimize BlendShapes components.
- Extract shared parameter-value, state-reachability and animation-curve analysis.
- Remove unreachable states and transitions while preserving Write Defaults binding coverage.
- Eliminate unused Animator parameter curves, including unobserved feedback cycles.
- Simplify provably constant static Blend Trees and merge compatible same-weight clips.
- Bake proven invariant material properties into build-owned material copies.
- Retain BlendShape freezing, zero-reset grouping, MMD protection, renderer exclusions and per-scope animation exclusions.
- Allow Avatar Optimizer to merge renderers carrying exclusion markers without a RequireComponent removal conflict.
- Use the new package ID io.github.noname0310.advanced-avatar-optimizer and renamed component types and assemblies. No legacy package or type aliases are provided.
