import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import {
	createReadStream,
	existsSync,
	readFileSync,
	realpathSync,
	statSync,
} from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export const CORPUS_PROFILES = [
	"smoke",
	"standard",
	"extended-formats",
	"retrieval",
	"faces",
	"video",
	"realworld",
	"import-10k",
	"scale",
	"negative",
] as const;

export type CorpusProfile = (typeof CORPUS_PROFILES)[number];

export interface CorpusTestEnvironment {
	MINNEX_LIBRARY_SOURCE_ROOT: string;
	MINNEX_PROCESSING_PROFILE: "offline-validation";
	MINNEX_DISABLE_NETWORK: "1";
}

export interface CorpusManifestItem {
	id: string;
	relativePath: string;
	kind?: string;
	sha256: string;
	byteSize: number;
	expected?: CorpusManifestExpectation;
	source?: Readonly<Record<string, unknown>>;
}

export type CapabilityState =
	| "required"
	| "allowed"
	| "not_applicable"
	| "blocked";

export const CAPABILITY_NAMES = [
	"file_discovery",
	"magic_container_detection",
	"kind_normalization",
	"metadata_exiftool",
	"metadata_ffprobe",
	"metadata_file_magic",
	"metadata_imagemagick_libvips",
	"metadata_libraw_preview",
	"metadata_codec_probe",
	"canonical_time",
	"camera_device_lens",
	"gps_location",
	"technical_dimensions",
	"technical_orientation",
	"technical_duration",
	"technical_frame_count",
	"technical_frame_rate",
	"technical_streams_tracks",
	"technical_color_profile",
	"technical_bit_depth",
	"technical_alpha_hdr_depth_gain_map",
	"thumbnail_generation",
	"ai_resize_input",
	"content_hash",
	"perceptual_hash",
	"color_analysis",
	"ai_object_scene",
	"face_detection_recognition",
	"video_keyframe_poster",
	"animated_frame_extraction",
	"sidecar_association",
	"related_asset_grouping",
	"failure_classification",
] as const;

const CAPABILITY_NAME_SET = new Set<string>(CAPABILITY_NAMES);

export type CapabilityName = (typeof CAPABILITY_NAMES)[number];

export interface RequiredCapabilityExpectation {
	readonly state: "required";
	readonly source: string;
	readonly assertion: string;
	readonly strategy?: string;
}

export interface ExplainedCapabilityExpectation {
	readonly state: "allowed" | "not_applicable" | "blocked";
	readonly reason: string;
	readonly source?: string;
	readonly assertion?: string;
	readonly strategy?: string;
}

export type CapabilityExpectation =
	| RequiredCapabilityExpectation
	| ExplainedCapabilityExpectation;

export interface CorpusManifestExpectation
	extends Readonly<Record<string, unknown>> {
	readonly capabilities: Readonly<
		Record<CapabilityName, CapabilityExpectation>
	>;
	readonly scale_template_expectation_ref?: string;
	readonly scale_template_item_id?: string;
	readonly scale_template_relative_path?: string;
}

export interface CorpusHandle {
	profile: CorpusProfile;
	root: string;
	corpusRoot: string;
	cacheRoot: string;
	manifestRoot: string;
	manifestPath: string;
	groupManifestPath?: string;
	statePath: string;
	env: CorpusTestEnvironment;
	items: readonly CorpusManifestItem[];
	itemById: ReadonlyMap<string, CorpusManifestItem>;
	setupCommand: readonly string[];
	setupStdout: string;
	setupStderr: string;
}

export interface SetupCorpusOptions {
	repoRoot?: string;
	corpusRoot?: string;
	cacheRoot?: string;
	manifestRoot?: string;
	python?: string;
	setupArgs?: readonly string[];
	/** Use an already materialized corpus and verify its declared state. */
	useExistingMaterialization?: boolean;
	verifyMaterialized?: boolean;
}

interface CommandResult {
	stdout: string;
	stderr: string;
}

const HARNESS_ROOT = dirname(fileURLToPath(import.meta.url));
const DEFAULT_REPO_ROOT = findRepoRoot(HARNESS_ROOT);
const PROFILE_SET: ReadonlySet<string> = new Set(CORPUS_PROFILES);
const CONFLICTING_SETUP_ARGS: ReadonlySet<string> = new Set([
	"--cache-root",
	"--corpus-root",
	"--dry-run",
	"--list-profiles",
	"--manifest-root",
	"--profile",
]);

export class CorpusSetupError extends Error {
	readonly command: readonly string[];
	readonly exitCode: number | null;
	readonly stdout: string;
	readonly stderr: string;

	constructor(
		message: string,
		command: readonly string[],
		exitCode: number | null,
		stdout: string,
		stderr: string,
	) {
		super(message);
		this.name = "CorpusSetupError";
		this.command = command;
		this.exitCode = exitCode;
		this.stdout = stdout;
		this.stderr = stderr;
	}
}

export function isCorpusProfile(value: string): value is CorpusProfile {
	return PROFILE_SET.has(value);
}

export function corpusTestEnvironment(
	corpusRoot: string,
): CorpusTestEnvironment {
	return {
		MINNEX_LIBRARY_SOURCE_ROOT: resolve(corpusRoot),
		MINNEX_PROCESSING_PROFILE: "offline-validation",
		MINNEX_DISABLE_NETWORK: "1",
	};
}

export function materializedCorpusRelativePath(relativePath: string): string {
	const normalized = relativePath.replaceAll("\\", "/");
	if (process.platform !== "win32") {
		return normalized;
	}
	return normalized
		.split("/")
		.map((part) => part.replace(/[ .]+$/u, ""))
		.join("/");
}

export async function setupCorpus(
	profile: CorpusProfile,
	options: SetupCorpusOptions = {},
): Promise<CorpusHandle> {
	if (!isCorpusProfile(profile)) {
		throw new Error(`Unsupported corpus profile: ${profile}`);
	}

	const repoRoot = resolve(options.repoRoot ?? DEFAULT_REPO_ROOT);
	const corpusRoot = resolve(
		repoRoot,
		options.corpusRoot ?? "testdata/corpora",
	);
	const cacheRoot = resolve(
		repoRoot,
		options.cacheRoot ?? ".cache/minnex-testdata",
	);
	const manifestRoot = resolve(
		repoRoot,
		options.manifestRoot ?? "testdata/manifests",
	);
	const corpusDir = resolve(corpusRoot, profile);
	const defaultManifestPath = resolve(manifestRoot, `${profile}.manifest.json`);
	const defaultGroupManifestPath = resolve(
		manifestRoot,
		`${profile}.groups.json`,
	);
	if (profile !== "scale" && !existsSync(defaultManifestPath)) {
		throw new Error(
			`Corpus manifest is not available for profile ${profile}: ${defaultManifestPath}`,
		);
	}
	const python = options.python ?? process.env.PYTHON ?? "python3";
	const setupArgs = options.setupArgs ?? [];
	validateSetupArgs(setupArgs);
	const setupCommand = [
		python,
		"scripts/testdata/setup-testdata.py",
		"--profile",
		profile,
		"--corpus-root",
		corpusRoot,
		"--cache-root",
		cacheRoot,
		"--manifest-root",
		manifestRoot,
		...setupArgs,
	];

	const result = options.useExistingMaterialization
		? { stdout: "", stderr: "" }
		: await runCommand(setupCommand, repoRoot);
	const resolvedCorpusRoot = realpathSync(corpusRoot);
	const resolvedCorpusDir = realpathSync(corpusDir);
	const statePath = resolve(resolvedCorpusDir, ".setup-state.json");
	const state = readJsonObject(statePath);
	const env = corpusTestEnvironment(resolvedCorpusDir);
	verifyStateEnvironment(statePath, state, env);
	const scaleMode = profile === "scale" ? resolveScaleMode(state) : undefined;
	const manifestPath =
		profile === "scale"
			? resolveScaleManifestPath(statePath, state, "manifest_path")
			: defaultManifestPath;
	const groupManifestPath =
		profile === "scale"
			? resolveScaleManifestPath(statePath, state, "group_manifest_path")
			: defaultGroupManifestPath;

	const items = readCorpusItems(manifestPath);
	if (options.verifyMaterialized) {
		if (scaleMode === "db") {
			throw new Error(
				`${statePath}: verifyMaterialized is not valid for db_scale setup because media files are not materialized`,
			);
		}
		await verifyMaterializedItems(resolvedCorpusDir, items);
	}

	return {
		profile,
		root: resolvedCorpusDir,
		corpusRoot: resolvedCorpusRoot,
		cacheRoot,
		manifestRoot,
		manifestPath,
		groupManifestPath: existsSync(groupManifestPath)
			? groupManifestPath
			: undefined,
		statePath,
		env,
		items,
		itemById: new Map(items.map((item) => [item.id, item])),
		setupCommand,
		setupStdout: result.stdout,
		setupStderr: result.stderr,
	};
}

function resolveScaleManifestPath(
	statePath: string,
	state: Readonly<Record<string, unknown>>,
	key: "manifest_path" | "group_manifest_path",
): string {
	const scaleCorpus = state.scale_corpus;
	if (isRecord(scaleCorpus)) {
		return resolveStatePath(statePath, scaleCorpus, key);
	}
	const dbScale = state.db_scale;
	if (isRecord(dbScale)) {
		const dbKey =
			key === "manifest_path"
				? "template_manifest_path"
				: "template_group_manifest_path";
		return resolveStatePath(statePath, dbScale, dbKey);
	}
	throw new Error(
		`${statePath}: scale_corpus or db_scale must be an object for scale profile setup`,
	);
}

function resolveStatePath(
	statePath: string,
	stateObject: Readonly<Record<string, unknown>>,
	key: string,
): string {
	const path = stateObject[key];
	if (typeof path !== "string" || path.length === 0) {
		throw new Error(`${statePath}: ${key} must be a non-empty string`);
	}
	if (!existsSync(path)) {
		throw new Error(`${statePath}: ${key} does not exist: ${path}`);
	}
	return path;
}

function resolveScaleMode(
	state: Readonly<Record<string, unknown>>,
): "filesystem" | "db" {
	if (isRecord(state.db_scale)) {
		return "db";
	}
	return "filesystem";
}

function validateSetupArgs(setupArgs: readonly string[]): void {
	for (const arg of setupArgs) {
		if (!arg.startsWith("--")) {
			continue;
		}

		const flag = arg.split("=", 1)[0];
		if (CONFLICTING_SETUP_ARGS.has(flag)) {
			throw new Error(
				`${flag} is controlled by setupCorpus and cannot be passed through setupArgs`,
			);
		}
	}
}

function findRepoRoot(startDirectory: string): string {
	let candidate = resolve(startDirectory);
	for (let depth = 0; depth < 8; depth += 1) {
		if (existsSync(resolve(candidate, "scripts/testdata/setup-testdata.py"))) {
			return candidate;
		}
		const parent = resolve(candidate, "..");
		if (parent === candidate) {
			break;
		}
		candidate = parent;
	}

	throw new Error(`Unable to locate repository root from ${startDirectory}`);
}

function setupCommandEnvironment(): Record<string, string | undefined> {
	const {
		MINNEX_LIBRARY_SOURCE_ROOT: _sourceRoot,
		MINNEX_PROCESSING_PROFILE: _processingProfile,
		...env
	} = process.env;
	env.MINNEX_DISABLE_NETWORK = "1";
	return env;
}

async function runCommand(
	command: readonly string[],
	cwd: string,
): Promise<CommandResult> {
	return new Promise((resolveCommand, rejectCommand) => {
		const child = spawn(command[0], command.slice(1), {
			cwd,
			env: setupCommandEnvironment(),
			stdio: ["ignore", "pipe", "pipe"],
		});
		const stdout: string[] = [];
		const stderr: string[] = [];

		child.stdout.setEncoding("utf-8");
		child.stderr.setEncoding("utf-8");
		child.stdout.on("data", (chunk: string) => stdout.push(chunk));
		child.stderr.on("data", (chunk: string) => stderr.push(chunk));
		child.on("error", (error: Error) => {
			rejectCommand(
				new CorpusSetupError(
					error.message,
					command,
					null,
					stdout.join(""),
					stderr.join(""),
				),
			);
		});
		child.on("close", (code: number | null) => {
			const joinedStdout = stdout.join("");
			const joinedStderr = stderr.join("");
			if (code !== 0) {
				rejectCommand(
					new CorpusSetupError(
						`Corpus setup failed with exit code ${code}: ${command.join(" ")}`,
						command,
						code,
						joinedStdout,
						joinedStderr,
					),
				);
				return;
			}
			resolveCommand({ stdout: joinedStdout, stderr: joinedStderr });
		});
	});
}

function readCorpusItems(manifestPath: string): readonly CorpusManifestItem[] {
	const manifest = readJsonObject(manifestPath);
	const rawItems = manifest.items;
	if (!Array.isArray(rawItems)) {
		throw new Error(`${manifestPath}: items must be an array`);
	}
	const scaleTemplateExpectations = readScaleTemplateExpectations(
		manifestPath,
		manifest,
	);

	return rawItems.map((rawItem, index) => {
		if (!isRecord(rawItem)) {
			throw new Error(`${manifestPath}: items[${index}] must be an object`);
		}
		return {
			id: requiredString(rawItem.id, `${manifestPath}: items[${index}].id`),
			relativePath: requiredString(
				rawItem.relative_path,
				`${manifestPath}: items[${index}].relative_path`,
			),
			kind: optionalString(
				rawItem.kind,
				`${manifestPath}: items[${index}].kind`,
			),
			sha256: requiredString(
				rawItem.sha256,
				`${manifestPath}: items[${index}].sha256`,
			),
			byteSize: requiredNumber(
				rawItem.byte_size,
				`${manifestPath}: items[${index}].byte_size`,
			),
			expected: parseCorpusManifestExpectation(
				rawItem.expected,
				`${manifestPath}: items[${index}].expected`,
				scaleTemplateExpectations,
			),
			source: isRecord(rawItem.source) ? rawItem.source : undefined,
		};
	});
}

function readScaleTemplateExpectations(
	manifestPath: string,
	manifest: Readonly<Record<string, unknown>>,
): ReadonlyMap<string, CorpusManifestExpectation> {
	const rawTemplates = manifest.scale_template_expectations;
	if (rawTemplates === undefined) {
		return new Map();
	}
	if (!Array.isArray(rawTemplates)) {
		throw new Error(
			`${manifestPath}: scale_template_expectations must be an array`,
		);
	}
	const templates = new Map<string, CorpusManifestExpectation>();
	for (const [index, rawTemplate] of rawTemplates.entries()) {
		if (!isRecord(rawTemplate)) {
			throw new Error(
				`${manifestPath}: scale_template_expectations[${index}] must be an object`,
			);
		}
		const itemId = requiredString(
			rawTemplate.item_id,
			`${manifestPath}: scale_template_expectations[${index}].item_id`,
		);
		if (templates.has(itemId)) {
			throw new Error(
				`${manifestPath}: scale_template_expectations[${index}].item_id duplicates ${itemId}`,
			);
		}
		templates.set(
			itemId,
			parseInlineCorpusManifestExpectation(
				rawTemplate.expected,
				`${manifestPath}: scale_template_expectations[${index}].expected`,
			),
		);
	}
	return templates;
}

function parseCorpusManifestExpectation(
	value: unknown,
	label: string,
	scaleTemplateExpectations: ReadonlyMap<string, CorpusManifestExpectation>,
): CorpusManifestExpectation | undefined {
	if (value === undefined) {
		return undefined;
	}
	if (!isRecord(value)) {
		throw new Error(`${label} must be an object`);
	}
	const scaleTemplateExpectationRef =
		value.scale_template_expectation_ref === undefined
			? undefined
			: requiredString(
					value.scale_template_expectation_ref,
					`${label}.scale_template_expectation_ref`,
				);
	if (
		scaleTemplateExpectationRef !== undefined &&
		value.capabilities !== undefined
	) {
		throw new Error(
			`${label} must not declare both capabilities and scale_template_expectation_ref`,
		);
	}
	const templateExpectation = resolveScaleTemplateExpectation(
		scaleTemplateExpectations,
		scaleTemplateExpectationRef,
		label,
	);
	const capabilities =
		value.capabilities === undefined
			? templateExpectation?.capabilities
			: parseCapabilityMap(value.capabilities, `${label}.capabilities`);
	if (capabilities === undefined) {
		throw new Error(
			`${label}.capabilities is required when expected is present`,
		);
	}
	const scaleTemplateItemId =
		value.scale_template_item_id === undefined
			? undefined
			: requiredString(
					value.scale_template_item_id,
					`${label}.scale_template_item_id`,
				);
	const scaleTemplateRelativePath = optionalString(
		value.scale_template_relative_path,
		`${label}.scale_template_relative_path`,
	);
	return {
		...(templateExpectation ?? {}),
		...value,
		capabilities,
		...(scaleTemplateExpectationRef === undefined
			? {}
			: { scale_template_expectation_ref: scaleTemplateExpectationRef }),
		...(scaleTemplateItemId === undefined
			? {}
			: { scale_template_item_id: scaleTemplateItemId }),
		...(scaleTemplateRelativePath === undefined
			? {}
			: { scale_template_relative_path: scaleTemplateRelativePath }),
	};
}

function parseInlineCorpusManifestExpectation(
	value: unknown,
	label: string,
): CorpusManifestExpectation {
	if (!isRecord(value)) {
		throw new Error(`${label} must be an object`);
	}
	if (value.capabilities === undefined) {
		throw new Error(
			`${label}.capabilities is required when expected is present`,
		);
	}
	return {
		...value,
		capabilities: parseCapabilityMap(
			value.capabilities,
			`${label}.capabilities`,
		),
	};
}

function resolveScaleTemplateExpectation(
	scaleTemplateExpectations: ReadonlyMap<string, CorpusManifestExpectation>,
	ref: string | undefined,
	label: string,
): CorpusManifestExpectation | undefined {
	if (ref === undefined) {
		return undefined;
	}
	const templateExpectation = scaleTemplateExpectations.get(ref);
	if (templateExpectation === undefined) {
		throw new Error(
			`${label}.scale_template_expectation_ref does not resolve: ${ref}`,
		);
	}
	return templateExpectation;
}

function parseCapabilityMap(
	value: unknown,
	label: string,
): Readonly<Record<CapabilityName, CapabilityExpectation>> {
	if (!isRecord(value)) {
		throw new Error(`${label} must be an object`);
	}
	for (const capabilityName of Object.keys(value)) {
		if (!CAPABILITY_NAME_SET.has(capabilityName)) {
			throw new Error(
				`${label}.${capabilityName} is not a supported capability`,
			);
		}
	}
	const capability = (name: CapabilityName): CapabilityExpectation =>
		parseCapabilityExpectation(value[name], `${label}.${name}`);
	return {
		file_discovery: capability("file_discovery"),
		magic_container_detection: capability("magic_container_detection"),
		kind_normalization: capability("kind_normalization"),
		metadata_exiftool: capability("metadata_exiftool"),
		metadata_ffprobe: capability("metadata_ffprobe"),
		metadata_file_magic: capability("metadata_file_magic"),
		metadata_imagemagick_libvips: capability("metadata_imagemagick_libvips"),
		metadata_libraw_preview: capability("metadata_libraw_preview"),
		metadata_codec_probe: capability("metadata_codec_probe"),
		canonical_time: capability("canonical_time"),
		camera_device_lens: capability("camera_device_lens"),
		gps_location: capability("gps_location"),
		technical_dimensions: capability("technical_dimensions"),
		technical_orientation: capability("technical_orientation"),
		technical_duration: capability("technical_duration"),
		technical_frame_count: capability("technical_frame_count"),
		technical_frame_rate: capability("technical_frame_rate"),
		technical_streams_tracks: capability("technical_streams_tracks"),
		technical_color_profile: capability("technical_color_profile"),
		technical_bit_depth: capability("technical_bit_depth"),
		technical_alpha_hdr_depth_gain_map: capability(
			"technical_alpha_hdr_depth_gain_map",
		),
		thumbnail_generation: capability("thumbnail_generation"),
		ai_resize_input: capability("ai_resize_input"),
		content_hash: capability("content_hash"),
		perceptual_hash: capability("perceptual_hash"),
		color_analysis: capability("color_analysis"),
		ai_object_scene: capability("ai_object_scene"),
		face_detection_recognition: capability("face_detection_recognition"),
		video_keyframe_poster: capability("video_keyframe_poster"),
		animated_frame_extraction: capability("animated_frame_extraction"),
		sidecar_association: capability("sidecar_association"),
		related_asset_grouping: capability("related_asset_grouping"),
		failure_classification: capability("failure_classification"),
	};
}

function parseCapabilityExpectation(
	value: unknown,
	label: string,
): CapabilityExpectation {
	if (!isRecord(value)) {
		throw new Error(`${label} must be an object`);
	}
	const rawState = value.state;
	if (!isCapabilityState(rawState)) {
		throw new Error(`${label}.state must be a known capability state`);
	}
	const source = optionalString(value.source, `${label}.source`);
	const assertion = optionalString(value.assertion, `${label}.assertion`);
	const reason = optionalString(value.reason, `${label}.reason`);
	const strategy = optionalString(value.strategy, `${label}.strategy`);
	if (rawState === "required") {
		if (source === undefined) {
			throw new Error(`${label}.source is required when state is required`);
		}
		if (assertion === undefined) {
			throw new Error(`${label}.assertion is required when state is required`);
		}
		if (reason !== undefined) {
			throw new Error(`${label}.reason must not be set when state is required`);
		}
		return {
			state: rawState,
			source,
			assertion,
			...(strategy === undefined ? {} : { strategy }),
		};
	}
	if (reason === undefined) {
		throw new Error(`${label}.reason is required when state is ${rawState}`);
	}
	return {
		state: rawState,
		...(source === undefined ? {} : { source }),
		...(assertion === undefined ? {} : { assertion }),
		reason,
		...(strategy === undefined ? {} : { strategy }),
	};
}

function isCapabilityState(value: unknown): value is CapabilityState {
	return (
		value === "required" ||
		value === "allowed" ||
		value === "not_applicable" ||
		value === "blocked"
	);
}

function verifyStateEnvironment(
	statePath: string,
	state: Readonly<Record<string, unknown>>,
	expected: CorpusTestEnvironment,
): void {
	const rawEnvironment = state.test_environment;
	if (!isRecord(rawEnvironment)) {
		throw new Error(`${statePath}: test_environment must be an object`);
	}

	for (const [name, expectedValue] of Object.entries(expected)) {
		if (rawEnvironment[name] !== expectedValue) {
			throw new Error(
				`${statePath}: test_environment.${name} expected ${expectedValue}, got ${String(rawEnvironment[name])}`,
			);
		}
	}
}

async function verifyMaterializedItems(
	corpusDir: string,
	items: readonly CorpusManifestItem[],
): Promise<void> {
	const errors: string[] = [];
	for (const item of items) {
		const path = resolve(
			corpusDir,
			materializedCorpusRelativePath(item.relativePath),
		);
		if (!existsSync(path)) {
			errors.push(`${item.id}: missing ${path}`);
			continue;
		}
		const stat = statSync(path);
		if (stat.size !== item.byteSize) {
			errors.push(
				`${item.id}: byte-size mismatch for ${path}: expected ${item.byteSize}, actual ${stat.size}`,
			);
			continue;
		}
		const sha256 = await sha256File(path);
		if (sha256 !== item.sha256) {
			errors.push(
				`${item.id}: SHA-256 mismatch for ${path}: expected ${item.sha256}, actual ${sha256}`,
			);
		}
	}

	if (errors.length > 0) {
		throw new Error(
			`Corpus materialization verification failed:\n- ${errors.join("\n- ")}`,
		);
	}
}

async function sha256File(path: string): Promise<string> {
	const hash = createHash("sha256");
	for await (const chunk of createReadStream(path)) {
		hash.update(chunk);
	}
	return hash.digest("hex");
}

function readJsonObject(path: string): Readonly<Record<string, unknown>> {
	const payload: unknown = JSON.parse(readFileSync(path, "utf-8"));
	if (!isRecord(payload)) {
		throw new Error(`${path} must contain a JSON object`);
	}
	return payload;
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function requiredString(value: unknown, label: string): string {
	if (typeof value !== "string" || value.trim().length === 0) {
		throw new Error(`${label} must be a non-empty string`);
	}
	return value;
}

function optionalString(value: unknown, label: string): string | undefined {
	if (value === undefined) {
		return undefined;
	}
	return requiredString(value, label);
}

function requiredNumber(value: unknown, label: string): number {
	if (
		typeof value !== "number" ||
		!Number.isFinite(value) ||
		!Number.isInteger(value) ||
		value < 0
	) {
		throw new Error(`${label} must be a non-negative integer`);
	}
	return value;
}
