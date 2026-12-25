import Uploader from './uploader.js';

function initFileUploads() {
    const containers = document.querySelectorAll('[data-file-upload]');
    containers.forEach(function (container) {
        if (container.dataset.uploaderInitialized === 'true') {
            return;
        }
        const fileInputElement = container.querySelector('input[type="file"]');
        const progressElement = container.querySelector('.progress');
        const progressbarElement = container.querySelector('.progress-bar');
        const addressInputElement = container.querySelector('input[type="text"], input[type="hidden"]');
        if (!fileInputElement || !progressElement || !progressbarElement || !addressInputElement) {
            return;
        }

        container.dataset.uploaderInitialized = 'true';
        const localization = container.querySelector('[data-upload-localization]');
        const dataset = localization ? localization.dataset : {};
        const sizeInMb = Number(container.dataset.sizeInMb || '0');
        const validExtensions = (container.dataset.validExtensions || '').split(' ').filter(Boolean);
        const uploadUrl = container.dataset.uploadUrl || '';

        new Uploader({
            fileInput: $(fileInputElement),
            progress: $(progressElement),
            progressbar: $(progressbarElement),
            addressInput: $(addressInputElement),
            sizeInMb: sizeInMb,
            validExtensions: validExtensions,
            uploadUrl: uploadUrl
        }).init({
            messages: {
                'default': dataset.default || 'Drag and drop a file here or click',
                'replace': dataset.replace || 'Drag and drop or click to replace',
                'remove': dataset.remove || 'Remove',
                'error': dataset.error || 'Ooops, something wrong happended.'
            },
            error: {
                'fileSize': dataset.fileSize || 'The file size is too big ({{ value }} max).',
                'minWidth': dataset.minWidth || 'The image width is too small ({{ value }}px min).',
                'maxWidth': dataset.maxWidth || 'The image width is too big ({{ value }}px max).',
                'minHeight': dataset.minHeight || 'The image height is too small ({{ value }}px min).',
                'maxHeight': dataset.maxHeight || 'The image height is too big ({{ value }}px max).',
                'imageFormat': dataset.imageFormat || 'The image format is not allowed ({{ value }} only).',
                'fileExtension': dataset.fileExtension || 'The file is not allowed ({{ value }} only).'
            }
        });
    });
}

if (document.readyState === 'complete') {
    initFileUploads();
} else {
    window.addEventListener('load', initFileUploads);
}
