/**
 * Lead conversion and record merges over REST, which Salesforce's REST API doesn't have, for the Sussman.Salesforce
 * clients (deployed by DeploySussmanHelpersAsync). Runs as the calling user (with sharing):
 *   POST /services/apexrest/sussman/v1/leads/convert  [{ "leadId": ..., "accountId": ..., ... }]  -> one result per lead
 *   POST /services/apexrest/sussman/v1/merge          { "masterId": ..., "duplicateIds": [...] } -> the merge's result
 */
@RestResource(urlMapping='/sussman/v1/*')
global with sharing class SussmanRecordService {
    global class ConvertRequest {
        public Id leadId;
        public Id accountId;
        public Id contactId;
        public Id ownerId;
        public String convertedStatus;
        public String opportunityName;
        public Boolean createOpportunity;
        public Boolean sendNotificationEmail;
        public Boolean overwriteLeadSource;
    }

    global class ConvertResult {
        public Boolean success;
        public Id leadId;
        public Id accountId;
        public Id contactId;
        public Id opportunityId;
        public List<Error> errors;
    }

    global class MergeRequest {
        public Id masterId;
        public List<Id> duplicateIds;
    }

    global class MergeResult {
        public Boolean success;
        public Id masterId;
        public List<Id> mergedIds;
        public List<Id> updatedRelatedIds;
        public List<Error> errors;
    }

    global class Error {
        public String statusCode;
        public String message;
        public List<String> fields;
    }

    @HttpPost
    global static void post() {
        RestResponse response = RestContext.response;
        response.addHeader('Content-Type', 'application/json');
        String path = RestContext.request.requestURI.substringAfter('/sussman/v1/');
        String body = RestContext.request.requestBody == null ? '' : RestContext.request.requestBody.toString();
        try {
            if (path == 'leads/convert') {
                response.responseBody = Blob.valueOf(JSON.serialize(convert((List<ConvertRequest>) JSON.deserialize(body, List<ConvertRequest>.class))));
            } else if (path == 'merge') {
                response.responseBody = Blob.valueOf(JSON.serialize(mergeRecords((MergeRequest) JSON.deserialize(body, MergeRequest.class))));
            } else {
                fail(response, 404, 'SUSSMAN_UNKNOWN_ENDPOINT', 'This version of the Sussman helper has nothing at ' + path + ': deploy the current one.');
            }
        } catch (Exception e) {
            fail(response, 400, e instanceof JSONException ? 'JSON_PARSER_ERROR' : 'HELPER_ERROR', e.getMessage());
        }
    }

    public static List<ConvertResult> convert(List<ConvertRequest> requests) {
        String defaultStatus;
        Boolean defaultStatusRead = false;
        List<Database.LeadConvert> converts = new List<Database.LeadConvert>();
        for (ConvertRequest r : requests) {
            Database.LeadConvert lc = new Database.LeadConvert();
            lc.setLeadId(r.leadId);
            if (r.accountId != null) { lc.setAccountId(r.accountId); }
            if (r.contactId != null) { lc.setContactId(r.contactId); }
            if (r.ownerId != null) { lc.setOwnerId(r.ownerId); }
            if (r.opportunityName != null) { lc.setOpportunityName(r.opportunityName); }
            lc.setDoNotCreateOpportunity(r.createOpportunity == false);
            lc.setSendNotificationEmail(r.sendNotificationEmail == true);
            lc.setOverwriteLeadSource(r.overwriteLeadSource == true);
            // The org's first converted status, read once (MasterLabel, as Salesforce's LeadConvert examples use).
            if (r.convertedStatus == null && !defaultStatusRead) {
                List<LeadStatus> statuses = [SELECT MasterLabel FROM LeadStatus WHERE IsConverted = true ORDER BY SortOrder LIMIT 1];
                defaultStatus = statuses.isEmpty() ? null : statuses[0].MasterLabel;
                defaultStatusRead = true;
            }
            lc.setConvertedStatus(r.convertedStatus != null ? r.convertedStatus : defaultStatus);
            converts.add(lc);
        }

        List<ConvertResult> results = new List<ConvertResult>();
        Integer index = 0;
        for (Database.LeadConvertResult converted : Database.convertLead(converts, false)) {
            ConvertResult result = new ConvertResult();
            result.success = converted.isSuccess();
            result.leadId = requests[index++].leadId;
            result.accountId = converted.getAccountId();
            result.contactId = converted.getContactId();
            result.opportunityId = converted.getOpportunityId();
            result.errors = errors(converted.getErrors());
            results.add(result);
        }
        return results;
    }

    public static MergeResult mergeRecords(MergeRequest r) {
        MergeResult result = new MergeResult();
        result.masterId = r.masterId;
        SObject master = r.masterId.getSObjectType().newSObject(r.masterId);
        // All or nothing: a duplicate that fails undoes the others' merges (their results say why).
        Savepoint savepoint = Database.setSavepoint();
        result.success = true;
        result.mergedIds = new List<Id>();
        result.updatedRelatedIds = new List<Id>();
        result.errors = new List<Error>();
        // One result per duplicate.
        for (Database.MergeResult merged : Database.merge(master, r.duplicateIds, false)) {
            result.success &= merged.isSuccess();
            // Lists Salesforce leaves null when there's nothing in them.
            if (merged.getMergedRecordIds() != null) { result.mergedIds.addAll(merged.getMergedRecordIds()); }
            if (merged.getUpdatedRelatedIds() != null) { result.updatedRelatedIds.addAll(merged.getUpdatedRelatedIds()); }
            result.errors.addAll(errors(merged.getErrors()));
        }
        if (!result.success) {
            Database.rollback(savepoint);
            result.mergedIds.clear();
            result.updatedRelatedIds.clear();
        }
        return result;
    }

    private static List<Error> errors(List<Database.Error> failures) {
        List<Error> errors = new List<Error>();
        if (failures == null) {
            return errors;
        }
        for (Database.Error failure : failures) {
            Error error = new Error();
            error.statusCode = String.valueOf(failure.getStatusCode());
            error.message = failure.getMessage();
            error.fields = failure.getFields();
            errors.add(error);
        }
        return errors;
    }

    private static void fail(RestResponse response, Integer status, String code, String message) {
        response.statusCode = status;
        response.responseBody = Blob.valueOf(JSON.serialize(new List<Map<String, String>>{ new Map<String, String>{ 'errorCode' => code, 'message' => message } }));
    }
}
