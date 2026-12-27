(() => {
	"use strict";

	const REPO = "RainbowWolfer/SimpleFileExplorer";
	const RELEASE_API = `https://api.github.com/repos/${REPO}/releases/latest`;
	const ALLOWED_PREFIX = `https://github.com/${REPO}/`;

	const TITLES = {
		en: "Simple File Explorer – Fast, tabbed Windows file manager",
		zh: "Simple File Explorer – 轻快的多标签 Windows 文件资源管理器",
	};

	let currentTag = "v0.0.2";
	let currentArchLabel = "x64";

	function getLang() {
		return document.documentElement.dataset.lang === "zh" ? "zh" : "en";
	}

	function updatePrimaryButtonLabels() {
		const enLabel = document.getElementById("primary-download-label-en");
		const zhLabel = document.getElementById("primary-download-label-zh");
		if (enLabel) {
			enLabel.textContent = `Download ${currentTag} · ${currentArchLabel} installer`;
		}
		if (zhLabel) {
			zhLabel.textContent = `下载 ${currentTag} · ${currentArchLabel} 安装版`;
		}
	}

	function setLang(lang) {
		const next = lang === "zh" ? "zh" : "en";
		document.documentElement.dataset.lang = next;
		document.documentElement.lang = next === "zh" ? "zh-CN" : "en";
		document.title = TITLES[next];

		for (const btn of document.querySelectorAll("[data-set-lang]")) {
			const active = btn.getAttribute("data-set-lang") === next;
			btn.setAttribute("aria-pressed", active ? "true" : "false");
		}

		try {
			localStorage.setItem("sfe-lang", next);
		} catch {
			// Ignore storage restrictions.
		}
	}

	function wireLanguageSwitch() {
		const initial = getLang();
		setLang(initial);
		for (const btn of document.querySelectorAll("[data-set-lang]")) {
			btn.addEventListener("click", () => {
				setLang(btn.getAttribute("data-set-lang"));
			});
		}
	}

	function isSafeRepoUrl(url) {
		return typeof url === "string" && url.startsWith(ALLOWED_PREFIX);
	}

	function formatSizeMb(bytes) {
		if (!Number.isFinite(bytes) || bytes <= 0) {
			return "";
		}
		return `(${(bytes / (1024 * 1024)).toFixed(1)} MB)`;
	}

	function formatDate(iso, locale) {
		if (!iso) {
			return "";
		}
		const date = new Date(iso);
		if (Number.isNaN(date.getTime())) {
			return "";
		}
		return new Intl.DateTimeFormat(locale, {
			year: "numeric",
			month: "short",
			day: "numeric",
		}).format(date);
	}

	function classifyAsset(name) {
		if (typeof name !== "string") {
			return null;
		}
		if (name === "SHA256SUMS.txt") {
			return "checksums";
		}

		let arch = null;
		if (name.includes("_Win64_") || name.toLowerCase().includes("_x64_")) {
			arch = "Win64";
		} else if (name.toUpperCase().includes("_ARM64_")) {
			arch = "ARM64";
		}
		if (!arch) {
			return null;
		}

		if (name.endsWith("_Installer.exe")) {
			return `${arch}-Installer`;
		}
		if (name.endsWith("_Portable.exe") || name.endsWith("_Portable.zip")) {
			return `${arch}-Portable`;
		}
		return null;
	}

	async function detectPreferredArch() {
		try {
			if (navigator.userAgentData && typeof navigator.userAgentData.getHighEntropyValues === "function") {
				const hints = await navigator.userAgentData.getHighEntropyValues(["architecture"]);
				if (typeof hints.architecture === "string" && hints.architecture.toLowerCase().startsWith("arm")) {
					return "ARM64";
				}
			}
		} catch {
			// Default to Win64 when browser restricts architecture hints.
		}
		return "Win64";
	}

	function applyRelease(release, preferredArch) {
		const tag = typeof release.tag_name === "string" ? release.tag_name : "";
		if (!tag) {
			return;
		}
		currentTag = tag;

		const pillLink = document.getElementById("release-pill");
		const pillTextEn = document.getElementById("release-pill-text-en");
		const pillTextZh = document.getElementById("release-pill-text-zh");
		const statusEn = document.getElementById("release-status-en");
		const statusZh = document.getElementById("release-status-zh");
		const releasePageLink = document.getElementById("release-page-link");
		const checksumsLink = document.getElementById("checksums-link");
		const primaryBtn = document.getElementById("primary-download-btn");

		if (pillTextEn) {
			pillTextEn.textContent = `Latest release: ${tag}`;
		}
		if (pillTextZh) {
			pillTextZh.textContent = `最新版本：${tag}`;
		}
		if (pillLink && isSafeRepoUrl(release.html_url)) {
			pillLink.href = release.html_url;
		}
		if (releasePageLink && isSafeRepoUrl(release.html_url)) {
			releasePageLink.href = release.html_url;
		}

		const dateEn = formatDate(release.published_at, "en-US");
		const dateZh = formatDate(release.published_at, "zh-CN");
		if (statusEn && dateEn) {
			statusEn.textContent = `Released ${dateEn} · Windows 10 / 11 · Native x64 and ARM64 · MIT license`;
		}
		if (statusZh && dateZh) {
			statusZh.textContent = `发布于 ${dateZh} · Windows 10 / 11 · 原生 x64 与 ARM64 · MIT 开源协议`;
		}

		const assets = Array.isArray(release.assets) ? release.assets : [];
		const bySlot = new Map();

		for (const asset of assets) {
			if (!asset || !isSafeRepoUrl(asset.browser_download_url)) {
				continue;
			}
			const slot = classifyAsset(asset.name);
			if (!slot) {
				continue;
			}
			bySlot.set(slot, asset);

			if (slot === "checksums") {
				if (checksumsLink) {
					checksumsLink.href = asset.browser_download_url;
				}
				continue;
			}

			const link = document.querySelector(`[data-slot="${slot}"]`);
			if (link) {
				link.href = asset.browser_download_url;
				const sizeText = formatSizeMb(asset.size);
				const sizeEl = link.querySelector(".dl-size");
				if (sizeEl && sizeText) {
					sizeEl.textContent = sizeText;
				}
			}
		}

		const preferredSlot = `${preferredArch}-Installer`;
		const fallbackSlot = "Win64-Installer";
		const primaryAsset = bySlot.get(preferredSlot) || bySlot.get(fallbackSlot);
		if (primaryBtn && primaryAsset) {
			primaryBtn.href = primaryAsset.browser_download_url;
			currentArchLabel = bySlot.has(preferredSlot) && preferredArch === "ARM64" ? "ARM64" : "x64";
			updatePrimaryButtonLabels();
		}
	}

	async function hydrateLatestRelease() {
		const preferredArch = await detectPreferredArch();
		if (preferredArch === "ARM64") {
			currentArchLabel = "ARM64";
			updatePrimaryButtonLabels();
		}

		try {
			const response = await fetch(RELEASE_API, {
				headers: { Accept: "application/vnd.github+json" },
			});
			if (!response.ok) {
				return;
			}
			const data = await response.json();
			applyRelease(data, preferredArch);
		} catch {
			// Keep static fallback links working cleanly when offline or before first release.
		}
	}

	function wireLightbox() {
		const dialog = document.getElementById("lightbox-dialog");
		const img = document.getElementById("lightbox-image");
		const caption = document.getElementById("lightbox-caption");
		if (!dialog || !img || !caption || typeof dialog.showModal !== "function") {
			return;
		}

		let lastTrigger = null;

		for (const trigger of document.querySelectorAll("[data-lightbox-src]")) {
			trigger.addEventListener("click", () => {
				const src = trigger.getAttribute("data-lightbox-src");
				if (!src) {
					return;
				}
				const lang = getLang();
				const text = trigger.getAttribute(lang === "zh" ? "data-lightbox-caption-zh" : "data-lightbox-caption-en") || "";
				lastTrigger = trigger;
				img.src = src;
				img.alt = text;
				caption.textContent = text;
				dialog.showModal();
			});
		}

		dialog.addEventListener("close", () => {
			if (lastTrigger && typeof lastTrigger.focus === "function") {
				lastTrigger.focus();
			}
		});
	}

	wireLanguageSwitch();
	wireLightbox();
	hydrateLatestRelease();
})();
