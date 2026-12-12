import * as fs from "fs";
import * as path from "path";
// src/core/vercel-crons.ts
/**
* Reads the cron jobs of `vercel.json` when the build runs on Vercel. The SDKs inject the result into the server
* bundle as `globalThis._sentryVercelCronsConfig`, where `vercelCronsIntegration` reads it.
*
* @returns the JSON of the `crons` array, or `undefined` when there are no cron jobs to monitor.
*/
function readVercelCronsJson(rootDir) {
	if (!process.env.VERCEL) return;
	try {
		const vercelJson = JSON.parse(fs.readFileSync(path.join(rootDir, "vercel.json"), "utf8"));
		return Array.isArray(vercelJson.crons) && vercelJson.crons.length ? JSON.stringify(vercelJson.crons) : void 0;
	} catch (error) {
		if (error.code !== "ENOENT") console.warn("[Sentry] Could not read the cron jobs of vercel.json. Vercel Cron Jobs are not monitored.", error);
		return;
	}
}
export { readVercelCronsJson };

//# sourceMappingURL=vercel-crons.js.map