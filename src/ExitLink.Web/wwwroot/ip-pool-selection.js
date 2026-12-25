(() => {
    const selected = new Set();
    let pageIds = [];
    let observer = null;
    let syncQueued = false;

    const getRowCheckboxes = () => Array.from(document.querySelectorAll("[data-ip-pool-select]:not(:disabled)"));
    const getSelectAll = () => document.querySelector("[data-ip-pool-select-all]");
    const normalizeId = value => value === null || value === undefined ? "" : String(value);

    function setPageIds(ids) {
        pageIds = Array.isArray(ids) ? Array.from(new Set(ids.map(normalizeId).filter(Boolean))) : [];
    }

    function getCurrentPageIds() {
        if (pageIds.length > 0) return pageIds;

        return Array.from(new Set(getRowCheckboxes().map(checkbox => checkbox.value).filter(Boolean)));
    }

    function setActionState(count) {
        document.querySelectorAll("[data-ip-pool-selection-action]").forEach(button => {
            button.disabled = count === 0;
            button.classList.toggle("mud-button-disabled", count === 0);
            button.classList.toggle("ip-pool-selection-action-disabled", count === 0);
        });

        document.querySelectorAll("[data-ip-pool-selected-count]").forEach(label => {
            label.textContent = count > 0 ? ` (${count})` : "";
        });
    }

    function updateRowStates() {
        const checkboxes = getRowCheckboxes();
        for (const checkbox of checkboxes) {
            checkbox.checked = selected.has(checkbox.value);
            checkbox.closest("tr")?.classList.toggle("ip-pool-row-selected", checkbox.checked);
        }

        const selectAll = getSelectAll();
        if (selectAll) {
            const currentPageIds = getCurrentPageIds();
            const selectedInPage = currentPageIds.filter(id => selected.has(id)).length;
            selectAll.checked = currentPageIds.length > 0 && selectedInPage === currentPageIds.length;
            selectAll.indeterminate = selectedInPage > 0 && selectedInPage < currentPageIds.length;
        }
    }

    function updateUi() {
        updateRowStates();
        setActionState(selected.size);
    }

    function queueUpdateUi() {
        if (syncQueued) return;

        syncQueued = true;
        requestAnimationFrame(() => {
            syncQueued = false;
            updateUi();
        });
    }

    function startObserver() {
        if (observer !== null) return;

        observer = new MutationObserver(mutations => {
            for (const mutation of mutations) {
                for (const node of mutation.addedNodes) {
                    if (node.nodeType !== Node.ELEMENT_NODE) continue;
                    if (node.matches?.("[data-ip-pool-select], [data-ip-pool-select-all]")
                        || node.querySelector?.("[data-ip-pool-select], [data-ip-pool-select-all]")) {
                        queueUpdateUi();
                        return;
                    }
                }
            }
        });
        observer.observe(document.body, { childList: true, subtree: true });
    }

    function onChange(event) {
        const target = event.target;
        if (!(target instanceof HTMLInputElement)) return;

        if (target.matches("[data-ip-pool-select]")) {
            const id = normalizeId(target.value);
            if (target.checked) {
                selected.add(id);
            } else {
                selected.delete(id);
            }
            updateUi();
            return;
        }

        if (target.matches("[data-ip-pool-select-all]")) {
            for (const id of getCurrentPageIds()) {
                if (target.checked) {
                    selected.add(id);
                } else {
                    selected.delete(id);
                }
            }
            updateUi();
        }
    }

    window.exitLinkIpPoolSelection = {
        init(ids) {
            setPageIds(ids);
            if (document.body.dataset.ipPoolSelectionInitialized === "true") {
                updateUi();
                return;
            }

            document.body.dataset.ipPoolSelectionInitialized = "true";
            document.addEventListener("change", onChange);
            startObserver();
            updateUi();
        },
        clear(ids) {
            if (Array.isArray(ids)) {
                setPageIds(ids);
            }
            selected.clear();
            updateUi();
        },
        syncPage(ids) {
            setPageIds(ids);
            updateUi();
        },
        getSelectedIds() {
            return Array.from(selected, value => Number(value)).filter(Number.isSafeInteger);
        }
    };
})();
