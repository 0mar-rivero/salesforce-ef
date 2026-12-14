/** Tests of SussmanRecordService (deployed with it: Salesforce requires their coverage). */
@IsTest
private class SussmanRecordServiceTest {
    private static String post(String path, String body) {
        RestRequest request = new RestRequest();
        request.requestURI = '/services/apexrest/sussman/v1/' + path;
        request.httpMethod = 'POST';
        request.requestBody = Blob.valueOf(body);
        RestContext.request = request;
        RestContext.response = new RestResponse();
        SussmanRecordService.post();
        return RestContext.response.responseBody.toString();
    }

    private static String ok(String path, String body) {
        String response = post(path, body);
        System.assert(RestContext.response.statusCode == null || RestContext.response.statusCode == 200, response);
        return response;
    }

    @IsTest
    static void convertsLeads() {
        Lead lead = new Lead(LastName = 'Sussman Test', Company = 'Sussman Test Co ' + Crypto.getRandomInteger());
        insert lead;

        List<SussmanRecordService.ConvertResult> results = (List<SussmanRecordService.ConvertResult>) JSON.deserialize(
            ok('leads/convert', '[{"leadId":"' + lead.Id + '"}]'), List<SussmanRecordService.ConvertResult>.class);

        System.assert(results[0].success, JSON.serialize(results[0].errors));
        System.assertNotEquals(null, results[0].accountId);
        System.assertNotEquals(null, results[0].opportunityId);
    }

    @IsTest
    static void mergesRecords() {
        Account master = new Account(Name = 'Sussman Master ' + Crypto.getRandomInteger());
        Account duplicate = new Account(Name = 'Sussman Duplicate ' + Crypto.getRandomInteger());
        insert new List<Account>{ master, duplicate };
        insert new Contact(LastName = 'Sussman Child', AccountId = duplicate.Id);

        SussmanRecordService.MergeResult result = (SussmanRecordService.MergeResult) JSON.deserialize(
            ok('merge', '{"masterId":"' + master.Id + '","duplicateIds":["' + duplicate.Id + '"]}'), SussmanRecordService.MergeResult.class);

        System.assert(result.success, JSON.serialize(result.errors));
        System.assertEquals(1, [SELECT COUNT() FROM Contact WHERE AccountId = :master.Id]);
    }

    @IsTest
    static void mergesAreAllOrNothing() {
        Account master = new Account(Name = 'Sussman Master ' + Crypto.getRandomInteger());
        Account duplicate = new Account(Name = 'Sussman Duplicate ' + Crypto.getRandomInteger());
        Account gone = new Account(Name = 'Sussman Gone ' + Crypto.getRandomInteger());
        insert new List<Account>{ master, duplicate, gone };
        delete gone;

        SussmanRecordService.MergeResult result = (SussmanRecordService.MergeResult) JSON.deserialize(
            ok('merge', '{"masterId":"' + master.Id + '","duplicateIds":["' + duplicate.Id + '","' + gone.Id + '"]}'), SussmanRecordService.MergeResult.class);

        System.assert(!result.success, 'A merge with a deleted duplicate should fail.');
        System.assertEquals(1, [SELECT COUNT() FROM Account WHERE Id = :duplicate.Id], 'The other duplicate should be kept.');
    }

    @IsTest
    static void unknownPathsAndBadBodiesFail() {
        post('nope', '{}');
        System.assertEquals(404, RestContext.response.statusCode);
        post('merge', 'not json');
        System.assertEquals(400, RestContext.response.statusCode);
    }
}
