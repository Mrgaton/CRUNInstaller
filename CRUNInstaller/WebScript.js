(() => {
	const endpoint = "http://127.0.0.1:51214/api/v2/";
	const storageKey = "crun.web.session.v2";
	let connecting;

	class CrunError extends Error {
		constructor(code, message, status = 0) {
			super(message);
			this.name = "CrunError";
			this.code = code;
			this.status = status;
		}
	}

	async function request(route, options = {}) {
		const { token, json, signal, timeout = 10000, format = "json" } = options;
		const controller = new AbortController();
		const abort = () => controller.abort();
		const headers = {};
		let body = options.body;

		if (token) headers.Authorization = "Bearer " + token;
		if (json !== undefined) {
			headers["Content-Type"] = "application/json";
			body = JSON.stringify(json);
		}

		if (signal?.aborted) throw new CrunError("cancelled", "The request was cancelled.");
		signal?.addEventListener("abort", abort, { once: true });
		const timer = setTimeout(abort, timeout);

		try {
			const response = await fetch(endpoint + route, {
				method: json !== undefined || body !== undefined ? "POST" : "GET",
				cache: "no-store",
				credentials: "omit",
				redirect: "error",
				headers,
				body,
				signal: controller.signal,
			});

			if (!response.ok) {
				const data = await response.json().catch(() => null);
				throw new CrunError(data?.error?.code ?? "http_error",
					data?.error?.message ?? "HTTP " + response.status, response.status);
			}

			if (response.status === 204) return;
			if (format === "bytes") return new Uint8Array(await response.arrayBuffer());
			if (format === "text") return await response.text();
			try { return await response.json(); }
			catch (error) {
				if (controller.signal.aborted) throw error;
				throw new CrunError("invalid_response", "The local service did not return a CRUN response.");
			}
		} catch (error) {
			if (error instanceof CrunError) throw error;
			if (signal?.aborted) throw new CrunError("cancelled", "The request was cancelled.");
			if (controller.signal.aborted) throw new CrunError("timeout", "CRUN did not respond in time.");
			throw new CrunError("unreachable", "Could not reach CRUN. Check that it is open and that the browser allows local connections.");
		} finally {
			clearTimeout(timer);
			signal?.removeEventListener("abort", abort);
		}
	}

	function route(name, query) {
		return name + "?" + new URLSearchParams(query);
	}

	async function probe({ signal } = {}) {
		try {
			const status = await request("status", { signal, timeout: 1500 });
			if (status?.protocol !== "crun-web" || status.apiVersion !== 2)
				return { state: "incompatible", version: status?.version };
			return { state: "ready", ...status };
		} catch (error) {
			if (error.code === "cancelled") throw error;
			if (error.code === "invalid_response") return { state: "incompatible" };
			return { state: "unreachable", reason: error.code };
		}
	}

	function open(nonce) {
		const link = document.createElement("a");
		link.href = "crun://connect/v2/" + nonce;
		link.hidden = true;
		(document.body || document.documentElement).appendChild(link);
		try { link.click(); }
		finally { link.remove(); }
	}

	function delay(milliseconds, signal) {
		return new Promise((resolve, reject) => {
			if (signal?.aborted) {
				reject(new CrunError("cancelled", "The request was cancelled."));
				return;
			}

			const cancel = () => {
				clearTimeout(timer);
				reject(new CrunError("cancelled", "The request was cancelled."));
			};
			const timer = setTimeout(() => {
				signal?.removeEventListener("abort", cancel);
				resolve();
			}, milliseconds);

			signal?.addEventListener("abort", cancel, { once: true });
		});
	}

	function storedToken(value) {
		try {
			if (value === undefined) return window.sessionStorage.getItem(storageKey);
			if (value === null) window.sessionStorage.removeItem(storageKey);
			else window.sessionStorage.setItem(storageKey, value);
		} catch { }
	}

	function sessionClient(token, session) {
		const call = (name, options) => request(name, { ...options, token });
		return {
			session,
			files: {
				list: (path = "", { offset = 0, signal } = {}) => call(route("files/list", { path, offset }), { signal }),
				stat: (path = "", { signal } = {}) => call(route("files/stat", { path }), { signal }),
				readText: (path, { signal, timeout = 120000 } = {}) => call(route("files/read", { path }), { format: "text", signal, timeout }),
				readBytes: (path, { signal, timeout = 120000 } = {}) => call(route("files/read", { path }), { format: "bytes", signal, timeout }),
				write: (path, body, { signal, timeout = 120000 } = {}) => call(route("files/write", { path }), { body, signal, timeout }),
				mkdir: (path, { signal } = {}) => call("files/mkdir", { json: { path }, signal }),
				move: (source, destination, { signal } = {}) => call("files/move", { json: { source, destination }, signal }),
			},
			jobs: {
				copy: (source, destination, { signal } = {}) => call("jobs/copy", { json: { source, destination }, signal }),
				status: (id, { signal } = {}) => call(route("jobs/status", { id }), { signal }),
				cancel: (id, { signal } = {}) => call("jobs/cancel", { json: { id }, signal }),
				wait: async (id, { signal, onProgress } = {}) => {
					while (true) {
						const job = await call(route("jobs/status", { id }), { signal });
						onProgress?.(job);
						if (job.state !== "running" && job.state !== "cancelling") return job;
						await delay(300, signal);
					}
				},
			},
			revoke: async ({ signal } = {}) => {
				await call("session/revoke", { json: {}, signal });
				if (storedToken() === token) storedToken(null);
			},
		};
	}

	async function resume({ signal } = {}) {
		const token = storedToken();
		if (!token) return null;
		try {
			return sessionClient(token, await request("session", { token, signal, timeout: 1500 }));
		} catch (error) {
			if (error.status === 401) {
				storedToken(null);
				return null;
			}
			if (error.code === "unreachable" || error.code === "timeout") return null;
			throw error;
		}
	}

	async function connect({ access = "read", signal, onState } = {}) {
		if (access !== "read" && access !== "write")
			throw new CrunError("invalid_access", "Use read or write access.");
		if (connecting) throw new CrunError("approval_busy", "A connection is already in progress in this tab.");
		if (signal?.aborted) throw new CrunError("cancelled", "The request was cancelled.");

		connecting = true;
		try {
			if (window.top !== window)
				throw new CrunError("top_level_required", "Open this web program in its own tab.");
			if (!window.isSecureContext || !window.crypto)
				throw new CrunError("secure_context_required", "Open this web program over HTTPS.");

			const nonce = Array.from(window.crypto.getRandomValues(new Uint8Array(32)),
				(value) => value.toString(16).padStart(2, "0")).join("");
			onState?.("opening");
			open(nonce);
			onState?.("waiting");

			const deadline = Date.now() + 30000;
			do {
				const status = await probe({ signal });
				if (status.state === "incompatible")
					throw new CrunError("incompatible", "Update CRUN to use this web program.");
				if (status.state === "ready") {
					onState?.("authorizing");
					try {
						const { token, session } = await request("session", {
							json: { nonce, access }, signal, timeout: 180000,
						});
						storedToken(token);
						onState?.("connected");
						return sessionClient(token, session);
					} catch (error) {
						if (error.code !== "awaiting_launch" && error.code !== "approval_busy") throw error;
					}
				}
				await delay(400, signal);
			} while (Date.now() < deadline);

			throw new CrunError("launch_timeout", "CRUN Web could not open. Check the browser permission and the installed version, then try again.");
		} finally {
			connecting = false;
		}
	}

	window.Crun = Object.freeze({ connect, resume, probe, CrunError });
})();

var CrunHelper = null;
var CrunServer = null;

(() => {
	let width;
	let body = document.body || document.documentElement;

	let container = document.createElement("span");
	container.innerHTML = Array(100).join("wi");
	container.style.cssText = [
		"position:absolute",
		"width:auto",
		"font-size:128px",
		"left:-99999px",
	].join(" !important;");

	const getWidth = function (fontFamily) {
		container.style.fontFamily = fontFamily;

		body.appendChild(container);
		width = container.clientWidth;
		body.removeChild(container);

		return width;
	};

	window.isFontAvailable = function (font) {
		return (
			getWidth("monospace") !== getWidth(font + ",monospace") ||
			getWidth("sans-serif") !== getWidth(font + ",sans-serif") ||
			getWidth("serif") !== getWidth(font + ",serif")
		);
	};

	const targetedVersions = ["1.7.1.0"];

	const protocolPath = "crun://";

	function randomString(length) {
		let s = "";
		const chars =
			"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
		const limit = 256 - (256 % chars.length);
		while (s.length < length) {
			for (const value of window.crypto.getRandomValues(new Uint8Array(length))) {
				if (value < limit && s.length < length) s += chars[value % chars.length];
			}
		}

		return s;
	}

	let tokenKey = "CRNTOKEN";

	const tokenSize = 32;

	let token = window.localStorage.getItem(tokenKey);

	if (!token || token.length < tokenSize) {
		token = randomString(tokenSize);

		window.localStorage.setItem(tokenKey, token);
	}

	CrunHelper = {
		installPage: function () {
			window.location.replace(
				"https://github.com/Mrgaton/CRUNInstaller/releases/latest",
			);
		},

		installed: function () {
			return window.isFontAvailable("crun-rfont");
		},

		runElement: function (element) {
			let runType = element.getAttribute("type");
			let args = [];

			args.push(runType);

			switch (runType) {
				case "run":
					args.push(element.getAttribute("fileName") ?? "cmd.exe");
					args.push("args=" + (element.getAttribute("arguments") ?? ""));
					break;

				case "cmd":
					args.push(element.getAttribute("command") ?? "cmd.exe");
					args.push("autoclose=" + (element.getAttribute("autoclose") ?? "true"));
					break;

				case "zip":
					args.push(element.getAttribute("fileName") ?? "example.exe");
					args.push("zip=" + element.getAttribute("zip"));
					args.push("autoclose=" + (element.getAttribute("autoclose") ?? "true"));
					break;

				case "ps1":
					args.push(element.getAttribute("command") ?? "echo hola");
					args.push("autoclose=" + (element.getAttribute("autoclose") ?? "true"));
					break;

				case "eps1":
					args.push(element.getAttribute("command") ?? "echo hola");
					args.push("autoclose=" + (element.getAttribute("autoclose") ?? "true"));
					break;
			}

			args.push("shell=" + (element.getAttribute("shell") ?? "true"));
			args.push("hide=" + (element.getAttribute("hide") ?? "false"));
			args.push("uac=" + (element.getAttribute("uac") ?? "false"));

			this.runCore(...args);
		},

		runCore: function (...command) {
			command.push('tarjetVersion="' + targetedVersions.join(",") + '"');
			command.push("cname=" + window.location.hostname);
			command.push("ctoken=" + token);

			let iframe = document.createElement("iframe");
			iframe.style.display = "none";
			document.body.appendChild(iframe);
			iframe.src = protocolPath + parseToURI(command);
		},

		run: function (
			command,
			args,
			hide = false,
			shellExecute = false,
			uac = false,
			...extraParams
		) {
			if (uac && !shellExecute) {
				throw new Error("Shell must be enabled when elevating uac privileges.");
			}

			let internalArgs = [];

			internalArgs.push("run");

			internalArgs.push(command);
			internalArgs.push("args=" + (args || ""));
			internalArgs.push("uac=" + parseToBool(uac));
			internalArgs.push("shell=" + parseToBool(shellExecute));
			internalArgs.push("hide=" + parseToBool(hide));

			for (let i = 0; i < extraParams.length; i++) {
				let bool = typeof extraParams[i] === "boolean";

				internalArgs.push(bool ? parseToBool(extraParams[i]) : extraParams[i]);
			}

			this.runCore(...internalArgs);
		},

		runPs1: function (
			command,
			autoClose = false,
			hide = false,
			...extraParams
		) {
			let internalArgs = [];

			internalArgs.push("ps1");

			internalArgs.push(command);
			internalArgs.push("hide=" + parseToBool(hide));
			internalArgs.push("autoClose=" + parseToBool(autoClose));

			for (let i = 0; i < extraParams.length; i++) {
				let bool = typeof extraParams[i] === "boolean";

				internalArgs.push(bool ? parseToBool(extraParams[i]) : extraParams[i]);
			}

			this.runCore(...internalArgs);
		},

		runZip: function (
			file,
			zip,
			hide = false,
			shellExecute = false,
			uac = false,
			...extraParams
		) {
			this.runCore(
				"zip",
				file,
				"zip=" + zip,
				"uac=" + parseToBool(uac),
				"shell=" + parseToBool(shellExecute),
				"hide=" + parseToBool(hide),
				...extraParams.map(param => typeof param === "boolean" ? parseToBool(param) : param),
			);
		},

		runCmd: function (
			command,
			autoClose = false,
			hide = false,
			...extraParams
		) {
			let internalArgs = [];

			internalArgs.push("cmd");

			internalArgs.push(command);
			internalArgs.push("hide=" + parseToBool(hide));
			internalArgs.push("autoClose=" + parseToBool(autoClose));

			for (let i = 0; i < extraParams.length; i++) {
				let bool = typeof extraParams[i] === "boolean";

				internalArgs.push(bool ? parseToBool(extraParams[i]) : extraParams[i]);
			}

			this.runCore(...internalArgs);
		},
	};

	function parseToBool(bool) {
		return bool ? "1" : "0";
	}

	function parseFromBool(str) {
		return (
			str === "1" ||
			str === "true" ||
			str === "yes" ||
			str === "y" ||
			str === "ok"
		);
	}

	function cleanPath(path) {
		return path.replace(/\//g, "\\").replace(/\\\\/g, "\\");
	}

	function parseToURI(...data) {
		let input = Array.isArray(data[0]) ? data[0] : data;

		return input.map(encodeURIComponent).join("/");
	}

	const uri = "http://127.0.0.1:51213";

	const cfetch = async (data, options = {}) => {
		if (!(await CrunServer.checkAndStart())) {
			throw new Error("CRUN server is unavailable.");
		}

		const res = await fetch(`${uri}/${data}`, {
			...options,
			headers: { ...options.headers, authorization: token },
		});

		const text = await res.text();

		if (!res.ok) {
			throw new Error(text || "HTTP " + res.status);
		}

		return text;
	};

	const api = async (route, args = {}) => {
		try {
			return JSON.parse(await cfetch(route, { method: "POST", body: JSON.stringify(args) }));
		} catch (error) {
			if (error.message.startsWith("Not found /" + route)) {
				throw new Error("Update CRUN to use " + route + ".");
			}

			throw error;
		}
	};

	function toBase64(data) {
		const bytes =
			typeof data === "string"
				? new TextEncoder().encode(data)
				: new Uint8Array(data.buffer ?? data, data.byteOffset ?? 0, data.byteLength);

		let binary = "";

		for (let i = 0; i < bytes.length; i += 0x8000) {
			binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
		}

		return btoa(binary);
	}

	function fromBase64(data) {
		return Uint8Array.from(atob(data), (char) => char.charCodeAt(0));
	}

	function toPng(data) {
		return data ? new Blob([fromBase64(data)], { type: "image/png" }) : null;
	}

	const openChannel = async (route, args, onMessage) => {
		if (!(await CrunServer.checkAndStart())) {
			throw new Error("CRUN server is unavailable.");
		}

		return await new Promise((resolve, reject) => {
			const socket = new WebSocket(uri.replace("http", "ws") + "/ws/" + route, ["crun", token]);
			socket.binaryType = "arraybuffer";

			let opened = false;
			let finish;

			const closed = new Promise((done) => (finish = done));

			socket.onopen = () => socket.send(JSON.stringify(args));

			socket.onmessage = (event) => {
				if (typeof event.data !== "string") return onMessage(new Uint8Array(event.data));

				const message = JSON.parse(event.data);

				if (message.type === "open") {
					opened = true;

					return resolve({
						info: message,
						closed,
						send: (data) => socket.send(data),
						sendJson: (data) => socket.send(JSON.stringify(data)),
						close: () => socket.close(),
					});
				}

				if (message.type === "error" && !opened) return reject(new Error(message.message));

				onMessage(message);
			};

			socket.onclose = () => {
				if (!opened) reject(new Error("CRUN could not open the channel."));

				finish();
			};
		});
	};

	const runRoute = (file, args, hide, shell, uac, async) => {
		if (uac && !shell) {
			throw new Error("Shell must be enabled when elevating uac privileges.");
		}

		return (
			"run?path=" +
			encodeURIComponent(cleanPath(file)) +
			"&args=" +
			encodeURIComponent(args) +
			"&hide=" +
			parseToBool(hide) +
			"&uac=" +
			parseToBool(uac) +
			"&shell=" +
			parseToBool(shell == null ? true : shell) +
			"&async=" +
			parseToBool(async)
		);
	};

	const trustedKey = "CRNTRUSTED";

	let healthInterval;

	const healthCheck = async () => {
		try {
			const response = await fetch(uri + "/health", {
				headers: {
					authorization: token,
				},
				signal: AbortSignal.timeout(600),
				method: "GET",
				priority: "high",
			});

			return response.status;
		} catch {
			return 0;
		}
	};

	document.addEventListener("click", function (event) {
		const button = event.target.closest?.("button");
		if (button) handleButtonClick(button);
	});

	function handleButtonClick(button) {
		const crunAttr = button.getAttribute("crun");

		if (!crunAttr) return;

		const sepIndex = crunAttr.indexOf(";");
		if (sepIndex === -1) {
			return;
		}

		const methodPathRaw = crunAttr.slice(0, sepIndex);
		const argsPart = crunAttr.slice(sepIndex + 1);

		const methodPath = methodPathRaw.trim();
		const argsArray = parseArguments(argsPart);

		const methodFunc = getMethodByPath(CrunServer, methodPath);

		if (typeof methodFunc === "function") {
			Promise.resolve()
				.then(() => methodFunc(...argsArray))
				.catch(console.error);
		} else {
			console.warn(`Method '${methodPath}' not found on CrunServer.`);
		}
	}

	function getMethodByPath(obj, path) {
		const parts = path.split(".");
		let current = obj;

		for (const part of parts) {
			if (current && typeof current === "object") {
				const keys = Object.keys(current);
				const matchedKey = keys.find(
					(key) => key.toLowerCase() === part.toLowerCase(),
				);
				if (matchedKey) {
					current = current[matchedKey];
				} else {
					return undefined;
				}
			} else {
				return undefined;
			}
		}

		return current;
	}

	function parseArguments(argsString) {
		return argsString.split(",").map((arg) => {
			const trimmed = arg.trim();
			const lowercased = trimmed.toLowerCase();

			if (lowercased === "") return "";
			if (lowercased === "true") return true;
			if (lowercased === "false") return false;
			if (!isNaN(trimmed)) return Number(trimmed);
			return trimmed;
		});
	}

	let lastRun = 0;
	let starting;

	CrunServer = {
		checkAndStart: async function () {
			const status = await healthCheck();
			if (status === 401 || status === 403) return false;
			if (status < 200 || status >= 300) {
				if (!starting) {
					if (Date.now() - lastRun < 10 * 1000) return false;
					lastRun = Date.now();
					CrunHelper.runCore("server");
					starting = (async () => {
						const deadline = Date.now() + (window.localStorage.getItem(trustedKey) ? 4 : 60) * 1000;
						do {
							await new Promise((resolve) => setTimeout(resolve, 250));
							const current = await healthCheck();
							if (current >= 200 && current < 300) return true;
							if (current === 401 || current === 403) return false;
						} while (Date.now() < deadline);
						return false;
					})().finally(() => {
						starting = null;
					});
				}

				if (!(await starting)) return false;
			}

			window.localStorage.setItem(trustedKey, "1");

			if (!healthInterval) {
				healthInterval = setInterval(healthCheck, 7 * 1000);
			}

			return true;
		},

		stop: async function () {
			if (starting) await starting;
			clearInterval(healthInterval);
			healthInterval = null;
			const response = await fetch(uri + "/close", {
				method: "POST",
				headers: { authorization: token },
				signal: AbortSignal.timeout(600),
			});
			if (!response.ok) {
				throw new Error((await response.text()) || "HTTP " + response.status);
			}
		},

		runAsync: async function (
			file,
			args = "",
			hide = false,
			shell = true,
			uac = false,
		) {
			return await CrunServer.run(file, args, hide, shell, uac, true);
		},

		run: async function (
			file,
			args = "",
			hide = false,
			shell = true,
			uac = false,
			async = false,
		) {
			return await cfetch(runRoute(file, args, hide, shell, uac, async));
		},

		exec: async function (file, args = "", hide = true, uac = false) {
			const res = await cfetch(runRoute(file, args, hide, true, uac, false) + "&detail=1");

			try {
				const result = JSON.parse(res);
				if (typeof result.stdout === "string") return result;
			} catch { }

			throw new Error("Update CRUN to use exec.");
		},

		runPowershell: async function (
			command,
			autoclose = true,
			hide = false,
			uac = false,
			shell = true,
		) {
			const script = ("& " + command)
				.replace(/(\\*)"/g, '$1$1\\"')
				.replace(/(\\+)$/, "$1$1");

			return await CrunServer.run(
				"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe",
				"-NoLogo -NoProfile -ExecutionPolicy Bypass" +
				(autoclose ? " -NonInteractive" : " -NoExit") +
				' -Command "' +
				script +
				'"',
				hide,
				shell,
				uac,
				!autoclose,
			);
		},

		files: {
			write: async function (path, content) {
				if (!path) path = ".";

				await cfetch("write?path=" + encodeURIComponent(path), {
					method: "POST",
					body: content,
				});

				return true;
			},

			exist: async function (path) {
				if (!path) path = ".";

				const res = await cfetch("exist?path=" + encodeURIComponent(path));

				let out = res.trim().toLocaleLowerCase();

				return parseFromBool(out);
			},

			list: async function (path, pattern = "") {
				if (!path) path = ".";

				const res = await cfetch(
					"list?path=" +
						encodeURIComponent(path) +
						"&pattern=" +
						encodeURIComponent(pattern),
				);

				return res ? res.split("\n") : [];
			},

			read: async function (path) {
				return await cfetch("read?path=" + encodeURIComponent(path));
			},

			readBytes: async function (path) {
				const res = await cfetch(
					"read?path=" + encodeURIComponent(path) + "&base64=true",
				);

				return fromBase64(res);
			},

			move: async function (oldPath, newPath) {
				return await cfetch(
					"move?path=" +
					encodeURIComponent(oldPath) +
					"&new=" +
					encodeURIComponent(newPath),
				);
			},

			download: async function (url, path) {
				return await cfetch(
					"download?url=" +
					encodeURIComponent(url) +
					"&path=" +
					encodeURIComponent(path),
				);
			},

			delete: async function (path) {
				return await cfetch("delete?path=" + encodeURIComponent(path));
			},

			attributes: async function (path) {
				return await cfetch("attributes?path=" + encodeURIComponent(path));
			},

			readRange: async function (path, offset = 0, length = 65536) {
				return fromBase64(
					await cfetch(
						"read?path=" + encodeURIComponent(path) + "&offset=" + offset + "&length=" + length,
					),
				);
			},

			writeAt: async function (path, offset, content) {
				await cfetch("write?path=" + encodeURIComponent(path) + "&offset=" + offset, {
					method: "POST",
					body: content,
				});

				return true;
			},

			append: async function (path, content) {
				await cfetch("write?path=" + encodeURIComponent(path) + "&append=true", {
					method: "POST",
					body: content,
				});

				return true;
			},

			stream: function (path, chunkSize = 1024 * 1024) {
				let offset = 0;

				return new ReadableStream({
					pull: async (controller) => {
						const chunk = await CrunServer.files.readRange(path, offset, chunkSize);
						offset += chunk.length;

						if (chunk.length) controller.enqueue(chunk);
						if (chunk.length < chunkSize) controller.close();
					},
				});
			},

			writer: function (path) {
				return new WritableStream({
					start: async () => {
						await CrunServer.files.write(path, "");
					},
					write: async (chunk) => {
						await CrunServer.files.append(path, chunk);
					},
				});
			},

			stat: async function (path) {
				return await api("files/stat", { path });
			},

			entries: async function (path, options = {}) {
				return await api("files/entries", { path, ...options });
			},

			mkdir: async function (path) {
				return await api("files/mkdir", { path });
			},

			copy: async function (source, destination, overwrite = false) {
				return await api("files/copy", { source, destination, overwrite });
			},

			zip: async function (source, destination) {
				return await api("files/zip", { source, destination });
			},

			extract: async function (source, destination, overwrite = true) {
				return await api("files/extract", { source, destination, overwrite });
			},

			hash: async function (path, algorithm = "SHA256") {
				return await api("files/hash", { path, algorithm });
			},

			setAttributes: async function (path, attributes) {
				return await api("files/attributes", { path, attributes });
			},

			drives: async function () {
				return await api("files/drives");
			},

			watch: async function (path, onChange, options = {}) {
				return await openChannel("watch", { path, ...options }, onChange);
			},
		},

		directory: {
			delete: async function (path, recursive = true) {
				return await cfetch(
					"delete?directory=true&path=" +
						encodeURIComponent(path) +
						"&recursive=" +
						recursive,
				);
			},

			list: async function (path, pattern) {
				return await CrunServer.files.list(path, pattern);
			},

			exist: async function (path) {
				const res = await cfetch(
					"exist?directory=true&path=" + encodeURIComponent(path || "."),
				);
				return parseFromBool(res.trim().toLowerCase());
			},

			getCurrentDirectory: async function () {
				return await cfetch("gcd");
			},

			setCurrentDirectory: async function (path) {
				return (await cfetch("scd?path=" + encodeURIComponent(path))) === "";
			},
		},

		services: {
			start: async function (name, ...args) {
				return await cfetch(
					"service/start?path=" +
					encodeURIComponent(name) +
					"&args=" +
					args
						.map(function (a) {
							return encodeURIComponent(a);
						})
						.join("|"),
				);
			},
			stop: async function (name) {
				return await cfetch("service/stop?path=" + encodeURIComponent(name));
			},

			restart: async function (name, ...args) {
				return await cfetch(
					"service/restart?path=" +
					encodeURIComponent(name) +
					"&args=" +
					args
						.map(function (a) {
							return encodeURIComponent(a);
						})
						.join("|"),
				);
			},

			startup: async function (name, mode) {
				return await api("service/startup", { name, mode });
			},

			info: async function (name) {
				const info = (
					await cfetch("service/info?path=" + encodeURIComponent(name))
				).split("|");

				return {
					name: info[0],
					type: info[1],
					start: info[2],
					status: info[3],
				};
			},

			list: async function () {
				let list = [];

				(await cfetch("service/list")).split("\n").filter(Boolean).forEach((element) => {
					const info = element.split("|");

					list.push({
						name: info[0],
						type: info[1],
						start: info[2],
						status: info[3],
					});
				});

				return list;
			},
		},

		registry: {
			get: async function (path, key) {
				return await cfetch(
					"registry/get?path=" + encodeURIComponent(path) + "&key=" + encodeURIComponent(key),
				);
			},

			set: async function (path, key, value, kind) {
				if (value instanceof Uint8Array) {
					value = Array.from(value, (byte) => byte.toString(16).padStart(2, "0")).join("");
				} else if (Array.isArray(value)) {
					value = value.join("\n");
				}

				return await cfetch(
					"registry/set?path=" +
					encodeURIComponent(path) +
					"&key=" +
					encodeURIComponent(key) +
					"&value=" +
					encodeURIComponent(value) +
					"&kind=" +
					encodeURIComponent(kind),
				);
			},

			delete: async function (path, key) {
				return await cfetch(
					"registry/delete?path=" + encodeURIComponent(path) + "&key=" + encodeURIComponent(key),
				);
			},

			list: async function (path) {
				return await cfetch("registry/list?path=" + encodeURIComponent(path));
			},

			values: async function (path) {
				return await api("registry/values", { path });
			},

			deleteKey: async function (path, recursive = false) {
				return await api("registry/deletekey", { path, recursive });
			},
		},

		processes: {
			list: async function () {
				return await api("process/list");
			},

			priority: async function (pid, level) {
				return await api("process/priority", { pid, level });
			},

			suspend: async function (pid) {
				return await api("process/suspend", { pid });
			},

			resume: async function (pid) {
				return await api("process/resume", { pid });
			},

			killTree: async function (pid) {
				return await api("process/killtree", { pid });
			},

			modules: async function (pid) {
				return await api("process/modules", { pid });
			},

			spawn: async function (file, args = [], options = {}) {
				let exitCode = null;

				const channel = await openChannel(
					"process",
					{
						path: cleanPath(file),
						args: typeof args === "string" ? [] : args,
						commandLine: typeof args === "string" ? args : undefined,
						cwd: options.cwd,
						env: options.env,
					},
					(message) => {
						if (message.type === "stdout") options.onStdout?.(message.data);
						else if (message.type === "stderr") options.onStderr?.(message.data);
						else if (message.type === "exit") exitCode = message.code;
					},
				);

				return {
					pid: channel.info.pid,
					write: (data) => channel.sendJson({ type: "stdin", data }),
					end: () => channel.sendJson({ type: "end" }),
					kill: () => channel.sendJson({ type: "kill" }),
					close: channel.close,
					exited: channel.closed.then(() => exitCode),
				};
			},
		},

		network: {
			ping: async function (host, options = {}) {
				return await api("net/ping", { host, ...options });
			},

			resolve: async function (host) {
				return await api("net/resolve", { host });
			},

			adapters: async function () {
				return await api("net/adapters");
			},

			connections: async function () {
				return await api("net/connections");
			},

			request: async function (url, options = {}) {
				const binary = options.body !== undefined && typeof options.body !== "string";

				const response = await api("net/http", {
					url,
					method: options.method,
					headers: options.headers,
					timeout: options.timeout,
					body: binary ? toBase64(options.body) : options.body,
					base64: binary,
				});

				const body = fromBase64(response.body);
				const text = () => new TextDecoder().decode(body);

				return {
					...response,
					body,
					ok: response.status >= 200 && response.status < 300,
					text,
					json: () => JSON.parse(text()),
				};
			},

			tcp: async function (host, port, options = {}) {
				const channel = await openChannel(
					"tcp",
					{ host, port, tls: options.tls, verify: options.verify, serverName: options.serverName },
					(message) => {
						if (message instanceof Uint8Array) options.onData?.(message);
						else if (message.type === "error") options.onError?.(new Error(message.message));
					},
				);

				return {
					write: channel.send,
					close: channel.close,
					closed: channel.closed,
				};
			},

			udp: async function (options = {}) {
				const channel = await openChannel(
					"udp",
					{ port: options.port, broadcast: options.broadcast },
					(message) => {
						if (message.type === "message") options.onMessage?.(fromBase64(message.data), message.host, message.port);
						else if (message.type === "error") options.onError?.(new Error(message.message));
					},
				);

				return {
					port: channel.info.port,
					send: (data, host, port) => channel.sendJson({ data: toBase64(data), host, port }),
					close: channel.close,
					closed: channel.closed,
				};
			},

			listen: async function (options = {}) {
				const channel = await openChannel(
					"listen",
					{ port: options.port, host: options.host },
					(message) => {
						if (message.type === "connection") options.onConnection?.(message.id, message.host, message.port);
						else if (message.type === "data") options.onData?.(message.id, fromBase64(message.data));
						else if (message.type === "disconnect") options.onDisconnect?.(message.id);
						else if (message.type === "error") options.onError?.(new Error(message.message));
					},
				);

				return {
					port: channel.info.port,
					send: (id, data) => channel.sendJson({ type: "send", id, data: toBase64(data) }),
					disconnect: (id) => channel.sendJson({ type: "disconnect", id }),
					close: channel.close,
					closed: channel.closed,
				};
			},
		},

		system: {
			info: async function () {
				return await api("system/info");
			},

			env: async function () {
				return await api("system/env");
			},

			setEnv: async function (name, value, target = "Process") {
				return await api("system/setenv", { name, value, target });
			},

			power: async function (action, options = {}) {
				return await api("system/power", { action, ...options });
			},

			programs: async function () {
				return await api("system/programs");
			},

			events: async function (log = "Application", count = 50) {
				return await api("system/events", { log, count });
			},

			wmi: async function (query, namespace) {
				return await api("wmi", /\s/.test(query) ? { query, namespace } : { class: query, namespace });
			},
		},

		firewall: {
			list: async function () {
				return await api("firewall/list");
			},

			add: async function (rule) {
				return await api("firewall/add", rule);
			},

			remove: async function (name) {
				return await api("firewall/remove", { name });
			},

			enable: async function (name, enabled = true) {
				return await api("firewall/enable", { name, enabled });
			},
		},

		tasks: {
			list: async function () {
				return await api("tasks/list");
			},

			run: async function (path) {
				return await api("tasks/run", { path });
			},

			create: async function (task) {
				return await api("tasks/create", task);
			},

			delete: async function (name) {
				return await api("tasks/delete", { name });
			},
		},

		desktop: {
			readClipboard: async function () {
				const clipboard = await api("desktop/clipboard");

				return { ...clipboard, image: toPng(clipboard.image) };
			},

			writeClipboard: async function (content) {
				if (typeof content === "string") content = { text: content };

				const image = content.image instanceof Blob ? await content.image.arrayBuffer() : content.image;

				return await api("desktop/setclipboard", { ...content, image: image ? toBase64(image) : undefined });
			},

			notify: async function (message, title) {
				return await api("desktop/notify", { message, title });
			},

			screenshot: async function (screen) {
				const shot = await api("desktop/screenshot", { screen });

				return { width: shot.width, height: shot.height, image: toPng(shot.png) };
			},

			windows: async function () {
				return await api("desktop/windows");
			},

			window: async function (handle, action, options = {}) {
				return await api("desktop/window", { handle, action, ...options });
			},

			keys: async function (keys) {
				return await api("desktop/keys", { keys });
			},

			type: async function (text) {
				return await api("desktop/type", { text });
			},

			mouse: async function (options) {
				return await api("desktop/mouse", options);
			},

			open: async function (target, args) {
				return await api("desktop/open", { target, args });
			},
		},

		dialogs: {
			open: async function (options = {}) {
				return await api("dialog/open", options);
			},

			save: async function (options = {}) {
				return await api("dialog/save", options);
			},

			folder: async function (title) {
				return await api("dialog/folder", { title });
			},

			message: async function (text, options = {}) {
				return await api("dialog/message", { text, ...options });
			},
		},

		managementSearch: async function (path) {
			const res = await cfetch(
				"management/query?path=" + encodeURIComponent(path),
			);

			return Object.fromEntries(
				res.split(/\r?\n/).flatMap((line) => {
					const index = line.indexOf("=");
					return index > 0 ? [[line.slice(0, index), line.slice(index + 1)]] : [];
				}),
			);
		},

		dllInvoke: async function (dll, method, returnType, params) {
			const buffers = Array.isArray(params)
				? params.some(([type]) => type.toLowerCase() === "buffer")
				: /(^|,)\s*buffer\s*=/i.test(params ?? "");

			if (Array.isArray(params)) params = JSON.stringify(params);

			const res = await cfetch(
				"dllinvoke?dll=" +
				encodeURIComponent(dll) +
				"&method=" +
				encodeURIComponent(method) +
				"&params=" +
				encodeURIComponent(params ?? "") +
				"&returnType=" +
				encodeURIComponent(returnType ?? "void"),
			);

			if (!buffers) return res;

			const output = JSON.parse(res);

			return { result: output.result, buffers: output.buffers.map(fromBase64) };
		},

		processList: async function () {
			return (await cfetch("plist"))
				.split("\n")
				.filter(Boolean)
				.map((line) => {
					const index = line.lastIndexOf("|");
					return { name: line.slice(0, index), pid: Number(line.slice(index + 1)) };
				});
		},

		getEnv: async function () {
			let response = (await cfetch("env")).split("\n");
			let env = {};

			for (let line of response) {
				if (!line.trim() || line.trim().startsWith("#")) continue;

				let index = line.indexOf("=");
				if (index === -1) continue;

				let key = line.slice(0, index).trim();
				let value = line.slice(index + 1).trim();
				env[key] = value;
			}

			return env;
		},

		killProcess: async function (...processNames) {
			return Number(
				await cfetch("pkill?name=" + encodeURIComponent(processNames.join("|"))),
			);
		},

		killProcessById: async function (pid) {
			return Number(await cfetch("pkill?pid=" + pid));
		},

		extractZip: async function (url, path) {
			return await cfetch(
				"unzip?url=" +
				encodeURIComponent(url) +
				"&path=" +
				encodeURIComponent(path),
			);
		},
	};
})();
