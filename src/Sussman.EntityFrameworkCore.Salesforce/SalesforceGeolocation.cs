using System.ComponentModel.DataAnnotations.Schema;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// A Salesforce geolocation field (<c>Location__c</c>) as a complex property: its latitude and longitude components
/// (<c>Location__Latitude__s</c>, <c>Location__Longitude__s</c>). A property of this type maps to the custom field named
/// after it (<c>Location</c> → <c>Location__c</c>); <c>HasSalesforceGeolocation("Store_Location__c")</c> names another.
/// Query distances with <c>EF.Functions.Distance</c>.
/// </summary>
[ComplexType]
public sealed class SalesforceGeolocation
{
    public SalesforceGeolocation()
    {
    }

    public SalesforceGeolocation(double? latitude, double? longitude)
    {
        Latitude = latitude;
        Longitude = longitude;
    }

    /// <summary>The latitude, from -90 to 90; null when the location is blank.</summary>
    public double? Latitude { get; set; }

    /// <summary>The longitude, from -180 to 180; null when the location is blank.</summary>
    public double? Longitude { get; set; }

    public override string ToString()
        => Latitude == null && Longitude == null ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Latitude}, {Longitude}");
}

/// <summary>The unit of <c>EF.Functions.Distance</c>.</summary>
public enum SalesforceDistanceUnit
{
    /// <summary>Kilometers (<c>'km'</c>).</summary>
    Kilometers,

    /// <summary>Miles (<c>'mi'</c>).</summary>
    Miles
}
