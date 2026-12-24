
const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const { webcrypto, randomUUID } = require("node:crypto");
const fs = require("node:fs");
const http = require("node:http");
const os = require("node:os");
const path = require("node:path");
const { setTimeout: delay } = require("node:timers/promises");
const { once } = require("node:events");
const { test } = require("node:test");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../CRUNInstaller/WebScript.js"), "utf8");
const executable = path.resolve(process.env.CRUN_TEST_EXE || path.join(__dirname, "../CRUNInstaller/bin/Debug/CRUNInstaller.exe"));

function browser(origin, port, registerInvitation) {
	const storage = new Map();
	let legacyLaunches = 0;
	const page = {
		isSecureContext: true,
		location: new URL(origin),
		crypto: webcrypto,
		localStorage: { getItem: () => "disposable-legacy-test-token-value" },
		sessionStorage: {
			getItem: key => storage.get(key) ?? null,
			setItem: (key, value) => storage.set(key, value),
			removeItem: key => storage.delete(key),
		},
	};
	page.top = page;

	const body = { appendChild() {}, removeChild() {} };
	const context = vm.createContext({
		window: page,
		document: {
			body,
			createElement: name => ({
				style: {},
				set src(_) { if (name === "iframe") legacyLaunches++; },
				click() { registerInvitation(new URL(this.href)); },
				remove() {},
			}),
			addEventListener() {},
		},
		URLSearchParams, AbortSignal, AbortController, setTimeout, clearTimeout,
		fetch(address, options) {
			const url = new URL(address);
			if (url.origin === "http://127.0.0.1:51213") return Promise.resolve(new Response(null, { status: 401 }));
			assert.equal(url.origin, "http://127.0.0.1:51214");
			return fetch("http://127.0.0.1:" + port + url.pathname + url.search, {
				...options,
				headers: { ...options.headers, Origin: origin },
			});
		},
	});

	vm.runInContext(source, context);
	return {
		sdk: page.Crun,
		token: () => storage.get("crun.web.session.v2"),
		legacy: context.CrunHelper,
		legacyServer: context.CrunServer,
		legacyLaunches: () => legacyLaunches,
	};
}

test("Web SDK and local HTTP contract", { skip: process.platform !== "win32", timeout: 30000 }, async t => {
	const parent = fs.realpathSync(os.homedir());
	const root = fs.mkdtempSync(path.join(parent, "crun-web-test-"));
	t.after(() => {
		const absolute = fs.realpathSync(root);
		assert.equal(path.dirname(absolute), parent);
		assert.ok(path.basename(absolute).startsWith("crun-web-test-"));
		fs.rmSync(absolute, { recursive: true });
	});
	const workspace = path.join(root, "workspace");
	const invitations = path.join(root, "invitations");
	const otherFolder = path.join(root, "other-folder");
	for (const directory of [workspace, invitations, otherFolder]) fs.mkdirSync(directory);
	fs.symlinkSync(otherFolder, path.join(workspace, "link"), "junction");

	const reservation = http.createServer();
	reservation.listen(0, "127.0.0.1");
	await once(reservation, "listening");
	const port = reservation.address().port;
	await new Promise(resolve => reservation.close(resolve));

	const host = [
		"$ErrorActionPreference = 'Stop'",
		"$ProgressPreference = 'SilentlyContinue'",
		"Add-Type -TypeDefinition @'",
		"using System;",
		"using System.Net;",
		"using System.Reflection;",
		"using System.Threading.Tasks;",
		"public static class CrunWebTestHost {",
		"    public static void Run(string file, string prefix, string invitations, string folder) {",
		"        var assembly = Assembly.LoadFrom(file);",
		"        var type = assembly.GetType(\"CRUNInstaller.Web.WebApi\", true);",
		"        var consent = new Func<string, bool, Task<string>>((origin, write) =>",
		"            Task.FromResult(origin == \"https://denied.example.test\" ? null : folder));",
		"        var api = Activator.CreateInstance(type, new object[] { invitations, consent });",
		"        using (var listener = new HttpListener()) {",
		"            listener.Prefixes.Add(prefix);",
		"            listener.Start();",
		"            var loop = (Task)type.GetMethod(\"Listen\").Invoke(api, new object[] { listener });",
		"            Console.ReadLine();",
		"            type.GetMethod(\"Shutdown\").Invoke(api, null);",
		"            listener.Stop();",
		"            loop.GetAwaiter().GetResult();",
		"        }",
		"    }",
		"}",
		"'@",
		"[CrunWebTestHost]::Run($env:CRUN_WEB_TEST_EXE, $env:CRUN_WEB_TEST_URL, $env:CRUN_WEB_TEST_INVITES, $env:CRUN_WEB_TEST_FOLDER)",
	].join("\n");
	const address = "http://127.0.0.1:" + port + "/";
	const child = spawn("powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", Buffer.from(host, "utf16le").toString("base64")], {
		windowsHide: true,
		env: {
			...process.env,
			CRUN_WEB_TEST_EXE: executable,
			CRUN_WEB_TEST_URL: address,
			CRUN_WEB_TEST_INVITES: invitations,
			CRUN_WEB_TEST_FOLDER: workspace,
		},
		stdio: ["pipe", "pipe", "pipe"],
	});
	const exited = once(child, "exit");
	let output = "";
	child.stdout.on("data", data => { output += data; });
	child.stderr.on("data", data => { output += data; });

	function invite(url) {
		assert.equal(url.protocol, "crun:");
		assert.equal(url.hostname, "connect");
		const nonce = url.pathname.split("/").at(-1);
		assert.match(nonce, /^[0-9a-f]{64}$/);
		fs.writeFileSync(path.join(invitations, nonce), "test consent", { flag: "wx" });
	}

	try {
		const editorOrigin = "https://editor.example.test";
		const readerOrigin = "https://reader.example.test";
		const editor = browser(editorOrigin, port, invite);
		const reader = browser(readerOrigin, port, invite);
		const refused = browser("https://denied.example.test", port, invite);
		let probe;

		for (let i = 0; i < 60 && child.exitCode === null; i++) {
			probe = await editor.sdk.probe();
			if (probe.state === "ready") break;
			await delay(70);
		}

		assert.equal(probe?.state, "ready", output);
		assert.equal(probe.apiVersion, 2);
		assert.equal(probe.version, "2.0.0.0");
		assert.equal(typeof editor.legacy.runZip, "function");
		assert.equal(await editor.legacyServer.checkAndStart(), false);
		assert.equal(editor.legacyLaunches(), 0);

		const noApproval = await fetch(address + "api/v2/session", {
			method: "POST",
			headers: { Origin: editorOrigin, "Content-Type": "application/json" },
			body: JSON.stringify({ nonce: "a".repeat(64), access: "read" }),
		});
		assert.equal(noApproval.status, 409);
		assert.equal((await noApproval.json()).error.code, "awaiting_launch");

		let approvalOpened = false;
		const opening = browser("https://opening.example.test", port, url => {
			approvalOpened = true;
			invite(url);
		});
		const active = opening.sdk.connect({ access: "read" });
		assert.equal(approvalOpened, true);
		await (await active).revoke();

		const [edit, read] = await Promise.all([editor.sdk.connect({ access: "write" }), reader.sdk.connect()]);
		assert.ok(edit.session.capabilities.includes("files.write"));
		assert.deepEqual(Array.from(read.session.capabilities), ["files.read"]);
		assert.equal((await editor.sdk.resume()).session.workspace, "workspace");
		await assert.rejects(refused.sdk.connect(), error => error.code === "approval_denied");

		const wrongOrigin = await fetch(address + "api/v2/session", {
			headers: { Origin: readerOrigin, Authorization: "Bearer " + editor.token() },
		});
		assert.equal(wrongOrigin.status, 401);
		assert.equal(wrongOrigin.headers.get("access-control-allow-origin"), readerOrigin);

		const preflight = await fetch(address + "api/v2/files/stat", {
			method: "OPTIONS", headers: { Origin: editorOrigin, "Access-Control-Request-Headers": "Authorization" },
		});
		assert.equal(preflight.status, 204);
		assert.equal(preflight.headers.get("access-control-allow-origin"), editorOrigin);

		await assert.rejects(read.files.write("read-only.txt", "x"), error => error.code === "write_denied");
		await assert.rejects(edit.files.stat("link"), error => error.code === "linked_path");
		await assert.rejects(edit.files.stat(root), error => error.code === "invalid_path");

		await edit.files.mkdir("docs");
		await edit.files.write("docs/café+%.txt", "texto largo");
		await edit.files.write("docs/café+%.txt", "á");
		assert.equal(await read.files.readText("docs/café+%.txt"), "á");
		assert.deepEqual(Array.from(await read.files.readBytes("docs/café+%.txt")), [195, 161]);
		assert.equal((await read.files.stat("docs/café+%.txt")).size, 2);
		const listed = await read.files.list("docs");
		assert.equal(listed.entries[0].name, "café+%.txt");
		assert.equal(listed.nextOffset, null);

		const copied = await edit.jobs.copy("docs/café+%.txt", "docs/copia.txt");
		await assert.rejects(read.jobs.status(copied.id), error => error.code === "unknown_job");
		const done = await edit.jobs.wait(copied.id);
		assert.equal(done.state, "completed");
		assert.equal(done.bytesCopied, 2);
		assert.equal((await edit.jobs.cancel(done.id)).state, "completed");
		await edit.files.move("docs/copia.txt", "archivo.txt");
		assert.equal(await read.files.readText("archivo.txt"), "á");

		await edit.revoke();
		assert.equal(await editor.sdk.resume(), null);
		await assert.rejects(edit.files.list(), error => error.status === 401);
		assert.equal((await read.files.list("docs")).entries.length, 1);
		await read.revoke();
	} finally {
		if (child.exitCode === null) {
			child.stdin.end("\n");
			if (!(await Promise.race([exited.then(() => true), delay(3000, false, { ref: false })]))) {
				child.kill();
				await exited;
			}
		}

	}
});
