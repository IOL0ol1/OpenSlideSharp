// The Open slide dialog: a file of this machine by path, browsed on the server, or a file uploaded from the browser.
(function () {
    'use strict';

    var dialog = document.getElementById('open-dialog');
    if (!dialog || typeof dialog.showModal !== 'function') {
        return;
    }

    var api = (dialog.dataset.api || '/api').replace(/\/$/, '');
    var pathInput = document.getElementById('open-path');
    var error = document.getElementById('open-error');
    var browseButton = document.getElementById('open-browse');
    var browserUp = document.getElementById('open-browser-up');
    var browserPath = document.getElementById('open-browser-path');
    var browserRoots = document.getElementById('open-browser-roots');
    var browserList = document.getElementById('open-browser-list');
    var localButton = document.getElementById('open-local');
    var closeButton = document.getElementById('open-dialog-close');
    var tabs = dialog.querySelectorAll('.open-tab');
    var panels = dialog.querySelectorAll('.open-panel');
    var uploadInput = document.getElementById('upload-input');
    var dropzone = document.getElementById('open-dropzone');
    var progress = document.getElementById('upload-progress');
    var uploadStatus = document.getElementById('upload-status');

    var currentDirectory = null; // the directory the browser lists
    var parentDirectory = null;
    var startPath = document.body.dataset.startPath || ''; // a slide whose directory to start in
    var browsing = false;
    var busy = false;
    var lastTab = 'local';

    function showError(message) {
        error.textContent = message || '';
        error.hidden = !message;
    }

    function readJson(response) {
        return response.json().catch(function () {
            return null;
        }).then(function (body) {
            if (!response.ok) {
                throw new Error((body && body.error) || ('The server answered ' + response.status + '.'));
            }

            return body;
        });
    }

    function formatSize(bytes) {
        var units = ['B', 'KB', 'MB', 'GB', 'TB'];
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.length - 1) {
            value /= 1024;
            unit += 1;
        }

        return unit === 0 ? bytes + ' B' : value.toFixed(1).replace(/\.0$/, '') + ' ' + units[unit];
    }

    function setBusy(value, label) {
        busy = value;
        localButton.disabled = value;
        browseButton.disabled = value;
        localButton.textContent = label || 'Open';
    }

    // ---- tabs --------------------------------------------------------------

    function selectTab(name) {
        lastTab = name;
        tabs.forEach(function (tab) {
            tab.setAttribute('aria-selected', tab.dataset.tab === name ? 'true' : 'false');
        });
        panels.forEach(function (panel) {
            panel.hidden = panel.dataset.panel !== name;
        });
    }

    tabs.forEach(function (tab) {
        tab.addEventListener('click', function () {
            selectTab(tab.dataset.tab);
        });
    });

    // ---- the dialog --------------------------------------------------------

    function show() {
        if (dialog.open) {
            return;
        }

        showError('');
        dialog.showModal();
        selectTab(lastTab);
        pathInput.focus();
        if (currentDirectory === null) {
            browse(pathInput.value || startPath);
        }
    }

    dialog.addEventListener('click', function (event) {
        if (event.target === dialog) {
            dialog.close();
        }
    });

    closeButton.addEventListener('click', function () {
        dialog.close();
    });

    Array.prototype.forEach.call(document.querySelectorAll('[data-open-dialog]'), function (button) {
        button.addEventListener('click', show);
    });

    // ---- browsing this machine ---------------------------------------------

    function browse(path) {
        if (browsing || busy) {
            return;
        }

        browsing = true;
        browserList.setAttribute('aria-busy', 'true');
        showError('');
        fetch(api + '/browse?path=' + encodeURIComponent(path || ''), { headers: { Accept: 'application/json' } })
            .then(readJson)
            .then(renderListing)
            .catch(function (e) {
                showError(e.message);
            })
            .then(function () {
                browsing = false;
                browserList.removeAttribute('aria-busy');
            });
    }

    function renderListing(data) {
        currentDirectory = data.path;
        parentDirectory = data.parent;
        browserPath.textContent = data.path;
        browserUp.disabled = !parentDirectory;

        browserRoots.textContent = '';
        (data.roots || []).forEach(function (root) {
            browserRoots.appendChild(entryButton(root, 'folder', null, root, function () {
                browse(root);
            }));
        });

        browserList.textContent = '';
        (data.directories || []).forEach(function (directory) {
            browserList.appendChild(entryButton(directory.name + '/', 'folder', null, directory.path, function () {
                browse(directory.path);
            }));
        });
        (data.slides || []).forEach(function (slide) {
            var meta = formatSize(slide.size) + (slide.format ? ' \u00b7 ' + slide.format : '');
            browserList.appendChild(entryButton(slide.name, null, meta, slide.path, function () {
                openPath(slide.path);
            }));
        });

        if (!data.directories.length && !data.slides.length) {
            var empty = document.createElement('li');
            empty.className = 'empty';
            empty.textContent = 'No subdirectories or slides.';
            browserList.appendChild(empty);
        }
    }

    function entryButton(text, className, meta, title, onClick) {
        var item = document.createElement('li');
        var button = document.createElement('button');
        button.type = 'button';
        button.title = title;
        button.textContent = text;
        if (className) {
            button.className = className;
        }

        if (meta) {
            var size = document.createElement('span');
            size.className = 'size';
            size.textContent = meta;
            button.appendChild(size);
        }

        button.addEventListener('click', onClick);
        item.appendChild(button);
        return item;
    }

    // ---- opening -----------------------------------------------------------

    function openPath(path) {
        var value = (path || '').trim();
        if (!value) {
            showError('Give the path of a slide, or upload one.');
            return;
        }

        if (busy) {
            return;
        }

        showError('');
        setBusy(true, 'Opening…');
        fetch(api + '/open', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ path: value })
        })
            .then(readJson)
            .then(function (slide) {
                location.href = slide.url;
            })
            .catch(function (e) {
                setBusy(false);
                showError(e.message);
            });
    }

    localButton.addEventListener('click', function () {
        openPath(pathInput.value);
    });

    pathInput.addEventListener('keydown', function (event) {
        if (event.key === 'Enter') {
            event.preventDefault();
            openPath(pathInput.value);
        }
    });

    browseButton.addEventListener('click', function () {
        browse(pathInput.value);
    });

    browserUp.addEventListener('click', function () {
        if (parentDirectory) {
            browse(parentDirectory);
        }
    });

    // ---- uploading ---------------------------------------------------------

    function upload(files) {
        var list = Array.prototype.slice.call(files || []);
        if (list.length === 0 || busy) {
            return;
        }

        showError('');
        setBusy(true, 'Open');
        var total = 0;
        list.forEach(function (file) {
            total += file.size;
        });
        var done = 0;
        var first = null;

        progress.hidden = false;
        progress.max = total || 1;
        progress.value = 0;
        uploadStatus.textContent = '';

        function fail(message) {
            setBusy(false);
            showError(message);
            uploadStatus.textContent = '';
            progress.hidden = true;
        }

        function next(index) {
            if (index === list.length) {
                setBusy(false);
                if (first) {
                    location.href = first;
                }
                return;
            }

            var file = list[index];
            var request = new XMLHttpRequest();
            request.open('POST', api + '/upload');
            request.responseType = 'json';
            request.upload.addEventListener('progress', function (event) {
                if (event.lengthComputable) {
                    progress.value = done + event.loaded;
                }
            });
            request.addEventListener('load', function () {
                var body = request.response;
                if (request.status === 200 && body && body.url) {
                    done += file.size;
                    progress.value = done;
                    first = first || body.url;
                    next(index + 1);
                } else {
                    fail((body && body.error) || ('The upload failed with HTTP ' + request.status + '.'));
                }
            });
            request.addEventListener('error', function () {
                fail('The upload failed.');
            });
            request.addEventListener('abort', function () {
                fail('The upload was cancelled.');
            });

            uploadStatus.textContent = 'Uploading ' + file.name + ' (' + (index + 1) + ' of ' + list.length + ')…';
            var form = new FormData();
            form.append('file', file, file.name);
            request.send(form);
        }

        next(0);
    }

    uploadInput.addEventListener('change', function () {
        upload(uploadInput.files);
        uploadInput.value = '';
    });

    ['dragenter', 'dragover'].forEach(function (name) {
        dropzone.addEventListener(name, function (event) {
            event.preventDefault();
            dropzone.classList.add('over');
        });
    });
    ['dragleave', 'drop'].forEach(function (name) {
        dropzone.addEventListener(name, function (event) {
            event.preventDefault();
            dropzone.classList.remove('over');
        });
    });
    dropzone.addEventListener('drop', function (event) {
        upload(event.dataTransfer.files);
    });

    // ---- removing a slide of the session, on the index page -----------------

    Array.prototype.forEach.call(document.querySelectorAll('.remove-slide'), function (button) {
        button.addEventListener('click', function () {
            if (!window.confirm('Remove this slide from the session?')) {
                return;
            }

            fetch(api + '/slides/' + encodeURIComponent(button.dataset.name), { method: 'DELETE' })
                .then(function (response) {
                    if (!response.ok && response.status !== 404) {
                        throw new Error('The server answered ' + response.status + '.');
                    }

                    location.reload();
                })
                .catch(function (e) {
                    window.alert(e.message);
                });
        });
    });

    if (document.body.dataset.openOnLoad === 'true') {
        show();
    }
}());
