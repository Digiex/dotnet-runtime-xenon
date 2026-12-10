// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The Xbox 360's local time zone (src/mono/xsdk). The console has no tzdata and no /etc/localtime, and the TZ xsdk sets
// at start-up for newlib is a POSIX rule, "<EST>5:00<EDT>4:00,M3.2.0/2:00:00,M11.1.0/2:00:00", which the Unix code
// would take for a file name under /usr/share/zoneinfo and, finding none, give UTC. The zone is made instead from
// what xsdk's TZ is made from: XAM's GetTimeZoneInformation, in Win32's layout, as TimeZoneInfo.Win32.cs makes the
// local zone from it, and with xsdk's offsets: the standard bias counts only where the zone has daylight saving.

namespace System
{
    public sealed partial class TimeZoneInfo
    {
        private const int XsdkNameChars = 32;

        // The console's zone, or null when it can't be read.
        private static unsafe TimeZoneInfo? GetXsdkLocalTimeZone()
        {
            int* biases = stackalloc int[3];
            ushort* dates = stackalloc ushort[16];
            char* names = stackalloc char[2 * XsdkNameChars];
            int answer;
            try
            {
                answer = Interop.Sys.XsdkGetTimeZone(biases, dates, names);
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
            if (answer < 0)
            {
                return null;
            }

            int bias = biases[0];
            int standardBias = biases[1];
            int daylightBias = biases[2];
            ushort* standardDate = dates;
            ushort* daylightDate = dates + 8;
            string standardName = XsdkName(names);
            string daylightName = XsdkName(names + XsdkNameChars);

            // SYSTEMTIME: year, month, day of week, day (the week in the month for a recurring date), hour, minute,
            // second, milliseconds. Month 0 is no daylight saving.
            bool daylightSaving = standardDate[1] != 0 && daylightDate[1] != 0;
            int standardWest = bias + (daylightSaving ? standardBias : 0);
            TimeSpan baseOffset = new TimeSpan(0, -standardWest, 0);
            string id = standardName.Length != 0 ? standardName : LocalId;

            AdjustmentRule[]? rules = null;
            if (daylightSaving &&
                XsdkTransition(daylightDate, out TransitionTime starts) &&
                XsdkTransition(standardDate, out TransitionTime ends) &&
                !starts.Equals(ends))
            {
                rules =
                [
                    AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date,
                        new TimeSpan(0, standardBias - daylightBias, 0), starts, ends)
                ];
            }

            try
            {
                return CreateCustomTimeZone(id, baseOffset, standardName.Length != 0 ? standardName : LocalId,
                    standardName, daylightName, rules, disableDaylightSavingTime: rules == null);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidTimeZoneException)
            {
                return null;
            }
        }

        private static unsafe string XsdkName(char* name)
        {
            int length = 0;
            while (length < XsdkNameChars && name[length] != '\0')
            {
                length++;
            }
            return new string(name, 0, length);
        }

        // A transition as TimeZoneInfo.Win32.cs reads one: a date with year 0 recurs, in its month's day-th such day of
        // the week, 5 the last; another happens once.
        private static unsafe bool XsdkTransition(ushort* date, out TransitionTime transition)
        {
            transition = default;
            int year = date[0], month = date[1], dayOfWeek = date[2], day = date[3];
            int hour = date[4], minute = date[5], second = date[6], milliseconds = date[7];
            if (month < 1 || month > 12 || hour > 23 || minute > 59 || second > 59 || milliseconds > 999)
            {
                return false;
            }
            try
            {
                DateTime timeOfDay = new DateTime(1, 1, 1, hour, minute, second, milliseconds);
                transition = year == 0
                    ? TransitionTime.CreateFloatingDateRule(timeOfDay, month, day, (DayOfWeek)dayOfWeek)
                    : TransitionTime.CreateFixedDateRule(timeOfDay, month, day);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }
}
