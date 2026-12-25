(function () {
    'use strict';

    function bindAutoSubmitFields() {
        const fields = document.querySelectorAll('[data-auto-submit="true"]');
        fields.forEach(function (field) {
            if (field.dataset.autoSubmitBound === 'true') {
                return;
            }
            field.dataset.autoSubmitBound = 'true';
            field.addEventListener('change', function () {
                if (field.form) {
                    field.form.submit();
                }
            });
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bindAutoSubmitFields);
    } else {
        bindAutoSubmitFields();
    }
})();
