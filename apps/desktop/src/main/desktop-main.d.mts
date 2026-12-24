export declare function resolvePackagedSidecarBinary(
	options?: Readonly<{
		resourcesDir?: string | null;
		platform?: string;
		existsSyncImpl?: (path: string) => boolean;
	}>,
): string | null;

export declare function resolveEngineLaunchSpec(
	options?: Readonly<{
		env?: Record<string, string | undefined>;
		isPackaged?: boolean;
		resourcesDir?: string | null;
		platform?: string;
		existsSyncImpl?: (path: string) => boolean;
	}>,
): Readonly<{
	kind: "packaged" | "repo";
	command: string;
	args: string[];
	cwd: string;
}>;

export declare function shouldStartLocalEngine(
	options?: Readonly<{
		env?: Record<string, string | undefined>;
		isPackaged?: boolean;
		resourcesDir?: string | null;
		platform?: string;
		existsSyncImpl?: (path: string) => boolean;
	}>,
): boolean;

export declare function readDesktopLaunchContract(
	env?: Record<string, string | undefined>,
): Readonly<{
	app: string;
	mode: string;
	sidecarUrl: string;
	sidecarLaunch: "start" | "connect";
	librarySourceRoot: string | null;
	processingProfile: string | null;
	networkDisabled: boolean;
}>;

export type WindowOptions = Readonly<{
	width: number;
	height: number;
	minWidth: number;
	minHeight: number;
	show: true;
	title: string;
	backgroundColor: string;
	autoHideMenuBar?: boolean;
	icon?: string;
	webPreferences: Readonly<{
		contextIsolation: true;
		nodeIntegration: false;
		sandbox: true;
		preload?: string;
	}>;
}>;

export declare function resolveDesktopWindowIcon(
	options?: Readonly<{
		platform?: string;
		appRoot?: string;
		existsSyncImpl?: (path: string) => boolean;
	}>,
): string | null;

export declare function createElectronWindowOptions(
	options?: Readonly<{
		preload?: string;
		platform?: string;
		appRoot?: string;
		existsSyncImpl?: (path: string) => boolean;
		dark?: boolean;
	}>,
): WindowOptions;

/** The page the window shows while the engine starts, and when it could not start. */
export declare function startPagePath(appRoot?: string): string;

export type FetchLike = (
	url: URL | string,
	init?: Readonly<{
		method?: string;
		headers?: Record<string, string>;
		body?: string;
		signal?: AbortSignal;
	}>,
) => Promise<
	Readonly<{
		ok: boolean;
		status?: number;
		statusText?: string;
		headers?: Readonly<{ get(name: string): string | null }>;
		text?(): Promise<string>;
	}>
>;

/** The app's address at the engine when the engine serves it; null when it answers without the app. */
export declare function resolveEngineAppUrl(
	options?: Readonly<{
		env?: Record<string, string | undefined>;
		fetchImpl?: FetchLike;
	}>,
): Promise<string | null>;

/** Keeps the window on the engine's origin; other addresses open in the system browser. */
export declare function keepWindowOnEngine(
	window: unknown,
	appUrl: string,
	shell?: Readonly<{ openExternal?(url: string): unknown }>,
): void;

export type EngineReadyAnnouncement = Readonly<{
	app: "photos";
	url: string;
	tokenFile: string;
	tlsUrl?: string;
	certSha256?: string;
}>;

export declare function parseReadyLine(
	line: string,
): EngineReadyAnnouncement | null;

export declare function installPinnedCertificateVerifier(
	session: Readonly<{
		setCertificateVerifyProc?(
			proc:
				| ((
						request: Readonly<{
							hostname: string;
							certificate?: Readonly<{ data?: string }>;
						}>,
						callback: (result: number) => void,
				  ) => void)
				| null,
		): void;
	}> | null | undefined,
	pinConfig:
		| Readonly<{
				url?: string;
				hostname?: string;
				tlsUrl?: string;
				certPinSha256?: string | null;
				certSha256?: string | null;
		  }>
		| null
		| undefined,
): boolean;

export type DataFolderError = Readonly<{
	code: "missing" | "not-a-folder";
	folder: string;
}>;

export type StartupStep = Readonly<{
	phase: string;
	label: string;
}>;

export declare function parseStartupStepLine(line: string): StartupStep | null;

export declare function terminateChildProcessTree(
	child: ProcessLike | null | undefined,
	options?: Readonly<{
		platform?: string;
		spawnSyncImpl?: (...args: unknown[]) => unknown;
		killImpl?: (pid: number, signal?: string | number) => unknown;
	}>,
): boolean;

export declare function parseDataFolderLine(
	line: string,
): DataFolderError | null;

export declare function createMissingDataFolder(folder: string): boolean;

export type EngineWait =
	| Readonly<{ ready: true }>
	| Readonly<{
			ready: false;
			reason: string;
			detail: string;
			dataFolderError?: DataFolderError;
	  }>;

/** Waits until the engine answers that it is ready, or says why the app could not start. */
export declare function waitForEngine(
	options?: Readonly<{
		env?: Record<string, string | undefined>;
		fetchImpl?: FetchLike;
		debug?: (event: string) => void;
		timeoutMs?: number;
		retryDelayMs?: number;
		attemptTimeoutMs?: number;
	}>,
): Promise<EngineWait>;

export type DesktopHelpActions = Readonly<{
	openLocalApiReference?: () => unknown;
	openLocalApiReferenceInBrowser?: () => unknown;
	copyMcpSetup?: () => unknown;
	openDataFolder?: () => unknown;
	openLogsFolder?: () => unknown;
	openThirdPartyNotices?: () => unknown;
	setTheme?: (theme: "system" | "light" | "dark") => unknown;
}>;

export type ApplicationMenuItem = Readonly<{
	label?: string;
	role?: string;
	type?: string;
	checked?: boolean;
	click?: () => unknown;
	submenu?: readonly ApplicationMenuItem[];
}>;

export declare function buildDesktopMcpSetupSnippet(
	options?: Readonly<{
		env?: Record<string, string | undefined>;
		platform?: string;
		resourcesDir?: string | null;
		existsSyncImpl?: (path: string) => boolean;
		readFileSyncImpl?: (path: string, encoding: string) => string;
	}>,
): string;

export declare function createDesktopHelpActions(
	options?: Readonly<{
		getWindow?: () => WindowLike | null;
		getEngine?: () => unknown;
		getEnv?: () => Record<string, string | undefined>;
		getAppUrl?: () => string | null;
		BrowserWindow?: (new (options: WindowOptions) => WindowLike) | null;
		fetchImpl?: FetchLike;
		appRoot?: string;
		platform?: string;
		resourcesDir?: string | null;
		clipboard?: Readonly<{ writeText?(text: string): void }> | null;
		shell?: Readonly<{
			openExternal?(url: string): unknown;
			openPath?(path: string): Promise<string> | string;
		}> | null;
		dialog?: Readonly<{
			showMessageBox?(...args: unknown[]): unknown;
		}> | null;
		existsSyncImpl?: (path: string) => boolean;
		mkdirSyncImpl?: (
			path: string,
			options?: Readonly<{ recursive?: boolean }>,
		) => unknown;
		readFileSyncImpl?: (path: string, encoding: string) => string;
		debug?: (event: string) => void;
	}>,
): Readonly<{
	openLocalApiReference: () => Promise<
		Readonly<{
			ok: boolean;
			url?: string;
			mode?: "window";
			reused?: boolean;
			reason?: string;
		}>
	>;
	openLocalApiReferenceInBrowser: () => Promise<
		Readonly<{ ok: boolean; url?: string; mode?: "browser"; reason?: string }>
	>;
	closeLocalApiReference: () => void;
	copyMcpSetup: () => Readonly<{
		ok: boolean;
		snippet: string;
		reason?: string;
	}>;
	openDataFolder: () => Promise<
		Readonly<{ ok: boolean; path: string; reason?: string }>
	>;
	openLogsFolder: () => Promise<
		Readonly<{ ok: boolean; path: string; reason?: string }>
	>;
	openThirdPartyNotices: () => Promise<
		Readonly<{ ok: boolean; url?: string; reason?: string }>
	>;
}>;

export declare function createApplicationMenuTemplate(
	options?: Readonly<{
		platform?: string;
		actions?: DesktopHelpActions;
		theme?: "system" | "light" | "dark";
	}>,
): ApplicationMenuItem[];

export declare function installApplicationMenu(
	options: Readonly<{
		electron?: ElectronLike;
		platform?: string;
		actions?: DesktopHelpActions;
		theme?: "system" | "light" | "dark";
	}>,
): void;

export declare function launchElectronDesktop(
	options?: Readonly<{
		electron?: ElectronLike;
		env?: Record<string, string | undefined>;
		argv?: readonly string[];
		fetchImpl?: FetchLike;
		childProcess?: Readonly<{
			spawn(
				command: string,
				args: readonly string[],
				options: unknown,
			): ProcessLike;
		}>;
		appRoot?: string;
		startTimeoutMs?: number;
		shutdownTimeoutMs?: number;
		retryDelayMs?: number;
		spawnSyncImpl?: (...args: unknown[]) => unknown;
		remoteConnectionFile?: string | null;
		resourcesDir?: string | null;
		servicesDir?: string | null;
		platform?: string;
		exitProcess?: ((code: number) => void) | null;
		smokeWaitMs?: number;
		smokeCaptureAttempts?: number;
	}>,
): Promise<
	Readonly<{
		window: WindowLike | null;
		sidecarProcess: ProcessLike | null;
		servicesAction?: string | null;
		servicesResult?: unknown;
		exitCode?: number;
	}>
>;

export interface ElectronLike {
	readonly app: Readonly<{
		setName?(name: string): void;
		setPath?(name: string, path: string): void;
		commandLine?: Readonly<{
			appendSwitch?(switchName: string, value?: string): void;
		}>;
		whenReady(): Promise<void>;
		on(
			eventName: string,
			handler: (event?: { preventDefault?(): void }) => void,
		): void;
		quit(): void;
	}>;
	readonly nativeTheme?: {
		themeSource?: "system" | "light" | "dark";
		readonly shouldUseDarkColors?: boolean;
	};
	readonly BrowserWindow: new (options: WindowOptions) => WindowLike;
	readonly Menu?: Readonly<{
		buildFromTemplate(template: readonly unknown[]): unknown;
		setApplicationMenu(menu: unknown): void;
	}>;
	readonly clipboard?: Readonly<{ writeText?(text: string): void }>;
	readonly shell?: Readonly<{
		openExternal?(url: string): unknown;
		openPath?(path: string): Promise<string> | string;
	}>;
	readonly dialog?: Readonly<{
		showMessageBox?(...args: unknown[]): unknown;
	}>;
}

export interface WindowLike {
	readonly webContents?: Readonly<{
		on?(
			eventName: string,
			handler: (
				event: Readonly<{ preventDefault?(): void }>,
				url: string,
			) => void,
		): void;
		setWindowOpenHandler?(
			handler: (
				details: Readonly<{ url: string }>,
			) => Readonly<{ action: string }>,
		): void;
		getURL?(): string;
		executeJavaScript?(code: string): Promise<unknown>;
	}>;
	on?(eventName: string, handler: (...args: unknown[]) => void): void;
	loadFile(
		filePath: string,
		options?: Readonly<{ query?: Record<string, string> }>,
	): Promise<void>;
	loadURL?(url: string): Promise<void>;
	show?(): void;
	focus?(): void;
	isDestroyed?(): boolean;
	isMinimized?(): boolean;
	restore?(): void;
}

export interface ProcessLike {
	pid?: number;
	kill?(signal?: string): void;
	once?(eventName: string, listener: (...args: unknown[]) => void): unknown;
	stderr?: unknown;
}
